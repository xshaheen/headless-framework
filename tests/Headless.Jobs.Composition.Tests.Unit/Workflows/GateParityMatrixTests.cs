// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Jobs.Provider;
using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Workflows;

/// <summary>
/// The timed-descendant claim gate is written three times: <see cref="ChainRunConditionRules" />, the in-memory store's
/// claim, and the relational stores' <see cref="TimedChildGateSql" />. This replays one grid through all three, so they
/// agree or a test fails instead of a production claim. The SQL runs on SQLite here; each server runs it in the
/// conformance suite.
/// </summary>
public sealed class GateParityMatrixTests : TestBase
{
    private const string _SelectedPath = "approve";
    private static readonly DateTimeOffset _Now = new(2026, 6, 17, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<RunCondition?, JobStatus, string?, string?> Cases()
    {
        RunCondition?[] conditions = [null, .. Enum.GetValues<RunCondition>().Cast<RunCondition?>()];
        JobStatus[] statuses =
        [
            JobStatus.Succeeded,
            JobStatus.DueDone,
            JobStatus.Failed,
            JobStatus.Cancelled,
            JobStatus.Skipped,
            JobStatus.Queued,
        ];
        (string? Selected, string? Declared)[] decisionPaths =
        [
            (_SelectedPath, _SelectedPath),
            (_SelectedPath, "reject"),
            (_SelectedPath, "Approve"),
            (null, _SelectedPath),
            (_SelectedPath, null),
            (null, null),
        ];
        var data = new TheoryData<RunCondition?, JobStatus, string?, string?>();

        foreach (var condition in conditions)
        {
            foreach (var status in statuses)
            {
                foreach (var (selected, declared) in decisionPaths)
                {
                    data.Add(condition, status, selected, declared);

                    // Only a decision condition reads the paths.
                    if (condition != RunCondition.OnDecision)
                    {
                        break;
                    }
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task in_memory_claim_gate_matches_the_shared_rules(
        RunCondition? condition,
        JobStatus parentStatus,
        string? selectedPath,
        string? declaredPath
    )
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a" });
        await using var serviceProvider = services.BuildServiceProvider();
        var store = new JobsInMemoryPersistenceProvider(serviceProvider);
        var (parent, child) = _Family(condition, parentStatus, selectedPath, declaredPath);
        await _AddFamilyAsync(store, parent, child);

        var claimed = await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);

        claimed.Any(x => x.Id == child.Id).Should().Be(_Admits(condition, parentStatus, selectedPath, declaredPath));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task relational_claim_gate_matches_the_shared_rules(
        RunCondition? condition,
        JobStatus parentStatus,
        string? selectedPath,
        string? declaredPath
    )
    {
        var tables = new JobsRelationalTables(SqliteDialect.Instance, "jobs");
        var table = tables.TimeJobs;
        var (parent, child) = _Family(condition, parentStatus, selectedPath, declaredPath);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
#pragma warning disable CA2100 // The text is built from table descriptors and the gate under test.
        command.CommandText =
            $"CREATE TABLE {table.Sql} ({table.Id} TEXT, {table.ParentId} TEXT, {table.Status} TEXT, "
            + $"{table.RunCondition} TEXT, {table.DecisionPath} TEXT, {table.SelectedDecisionPath} TEXT)";
        await command.ExecuteNonQueryAsync(AbortToken);

        foreach (var row in new[] { parent, child })
        {
            command.CommandText =
                $"INSERT INTO {table.Sql} VALUES (@id, @parentId, @status, @runCondition, @decisionPath, @selectedPath)";
            command.Parameters.Clear();
            command.Parameters.AddWithValue("@id", row.Id.ToString());
            command.Parameters.AddWithValue("@parentId", (object?)row.ParentId?.ToString() ?? DBNull.Value);
            command.Parameters.AddWithValue("@status", row.Status.ToString());
            command.Parameters.AddWithValue("@runCondition", (object?)row.RunCondition?.ToString() ?? DBNull.Value);
            command.Parameters.AddWithValue("@decisionPath", (object?)row.DecisionPath ?? DBNull.Value);
            command.Parameters.AddWithValue("@selectedPath", (object?)row.SelectedDecisionPath ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(AbortToken);
        }

        command.Parameters.Clear();
        command.Parameters.AddWithValue("@id", child.Id.ToString());
        command.CommandText =
            $"SELECT COUNT(*) FROM {table.Sql} WHERE {table.Id} = @id {TimedChildGateSql.Build(tables, "")}";
#pragma warning restore CA2100

        var admitted = await command.ExecuteScalarAsync(AbortToken);

        admitted.Should().Be(_Admits(condition, parentStatus, selectedPath, declaredPath) ? 1L : 0L);
    }

    // An ordinary write refuses decision metadata, which only a workflow enqueue may set, so the family is added
    // without it and the stored rows get it afterwards.
    private async Task _AddFamilyAsync(JobsInMemoryPersistenceProvider store, TimeJobEntity parent, TimeJobEntity child)
    {
        var (condition, declared, selected) = (child.RunCondition, child.DecisionPath, parent.SelectedDecisionPath);
        parent.SelectedDecisionPath = null;
        child.RunCondition = condition is RunCondition.OnDecision ? RunCondition.OnSuccess : condition;
        child.DecisionPath = null;

        await store.AddTimeJobsAsync([parent, child], AbortToken);

        var rows = _Rows(store);
        rows[parent.Id].SelectedDecisionPath = selected;
        rows[child.Id].RunCondition = condition;
        rows[child.Id].DecisionPath = declared;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_timeJobs")]
    private static extern ref ConcurrentDictionary<Guid, TimeJobEntity> _Rows(JobsInMemoryPersistenceProvider store);

    private static bool _Admits(RunCondition? condition, JobStatus status, string? selected, string? declared) =>
        !ChainRunConditionRules.IsParentTerminalGated(condition)
        || ChainRunConditionRules.ParentTerminalMatches(condition, status, selected, declared);

    private static (TimeJobEntity Parent, TimeJobEntity Child) _Family(
        RunCondition? condition,
        JobStatus parentStatus,
        string? selectedPath,
        string? declaredPath
    )
    {
        var parent = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "parent",
            Status = parentStatus,
            SelectedDecisionPath = selectedPath,
        };
        var child = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            ParentId = parent.Id,
            Function = "child",
            Status = JobStatus.Idle,
            ScheduledAt = _Now.AddMinutes(-5),
            RunCondition = condition,
            DecisionPath = declaredPath,
        };

        return (parent, child);
    }
}
