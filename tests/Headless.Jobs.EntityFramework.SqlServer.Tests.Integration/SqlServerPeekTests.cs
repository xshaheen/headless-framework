// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using Headless.Jobs;
using Headless.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>The peek conformance suite and the locked-row tests with READ_COMMITTED_SNAPSHOT off.</summary>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerPeekTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerPeekTestsBase<SqlServerJobsCoordinationFixture>(fixture, readsLastCommittedRow: false);

/// <summary>
/// Runs the peek conformance suite against SQL Server, and proves that no peek waits for a row another transaction has
/// locked.
/// </summary>
/// <remarks>
/// The scheduler peeks again while the job it has just claimed starts. The start locks the job's row and then the index
/// entry a waiting peek holds, so a peek that waits deadlocks with it, and SQL Server takes about five seconds to end that.
/// With READ_COMMITTED_SNAPSHOT on, the peek reads the row's last committed version; with it off, the peek skips the row.
/// </remarks>
public abstract class SqlServerPeekTestsBase<TFixture>(TFixture fixture, bool readsLastCommittedRow)
    : JobsPeekConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture
{
    private static readonly DateTimeOffset _Due = new(2099, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly TFixture _fixture = fixture;

    [Fact]
    public async Task time_job_peek_does_not_wait_for_a_row_another_transaction_has_locked()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("peek-locked-time", ct);
        var lockedId = Guid.NewGuid();
        var laterId = Guid.NewGuid();
        await _fixture.SeedTimeJobAsync(lockedId, "peek-locked", (int)JobStatus.Idle, null, ct, scheduledAt: _Due);
        await _fixture.SeedTimeJobAsync(
            laterId,
            "peek-locked",
            (int)JobStatus.Idle,
            null,
            ct,
            scheduledAt: _Due.AddHours(1)
        );

        var peek = await _PeekWhileLockedAsync(
            $"UPDATE {_fixture.QualifiedTimeJobsTable} SET [RetryCount] = [RetryCount] WHERE [Id] = @id;",
            lockedId,
            () => host.Persistence.GetEarliestTimeJobsAsync(ct),
            ct
        );

        peek.Jobs.Select(x => x.Id).Should().Equal(readsLastCommittedRow ? lockedId : laterId);
    }

    [Fact]
    public async Task cron_occurrence_peek_does_not_wait_for_a_row_another_transaction_has_locked()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("peek-locked-cron", ct);
        var definitionId = Guid.NewGuid();
        var lockedId = Guid.NewGuid();
        var laterId = Guid.NewGuid();
        await _fixture.SeedCronJobAsync(definitionId, "peek-locked", "0 0 * * * *", NodeDeathPolicy.Retry, ct);
        await _fixture.SeedIdleCronOccurrencesAsync(
            definitionId,
            NodeDeathPolicy.Retry,
            [(lockedId, _Due), (laterId, _Due.AddHours(1))],
            ct
        );

        var peek = await _PeekWhileLockedAsync(
            $"UPDATE {_fixture.QualifiedCronJobOccurrencesTable} SET [RetryCount] = [RetryCount] WHERE [Id] = @id;",
            lockedId,
            () => host.Persistence.GetEarliestAvailableCronOccurrenceAsync([], ct),
            ct
        );

        peek.Should().NotBeNull();
        peek.Id.Should().Be(readsLastCommittedRow ? lockedId : laterId);
    }

    [Fact]
    public async Task workflow_deadline_peek_does_not_wait_for_a_completion_row_another_transaction_has_locked()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("peek-locked-deadline", ct);
        var lockedId = await _EnqueueWithDeadlineAsync(host, _Due, ct);
        await _EnqueueWithDeadlineAsync(host, _Due.AddHours(1), ct);

        var peek = await _PeekWhileLockedAsync(
            $"UPDATE {_fixture.QualifiedTimeJobsTable} SET [RetryCount] = [RetryCount] "
                + $"WHERE [WorkflowId] = @id AND [Function] = '{JobContract.WorkflowCompletionFunction}';",
            lockedId,
            () => host.Persistence.GetNextWorkflowDeadlineAsync(ct),
            ct
        );

        peek.NextWakeAt.Should().Be(readsLastCommittedRow ? _Due : _Due.AddHours(1));
    }

    [Fact]
    public async Task peeks_run_on_a_pooled_connection_an_earlier_transaction_left_serializable()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("peek-serializable", ct);
        var jobId = Guid.NewGuid();
        await _fixture.SeedTimeJobAsync(jobId, "peek-pooled", (int)JobStatus.Idle, null, ct, scheduledAt: _Due);

        // The pool hands the connection it got back last to the next peek, and keeps the session's isolation level. The
        // transaction runs through the store's context, because EF Core's connections have a pool of their own.
        var factory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await transaction.CommitAsync(ct);
        }

        (await host.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs.Select(x => x.Id).Should().Equal(jobId);
        (await host.Persistence.GetEarliestAvailableCronOccurrenceAsync([], ct)).Should().BeNull();
        (await host.Persistence.GetNextWorkflowDeadlineAsync(ct)).NextWakeAt.Should().BeNull();
    }

    private Task<StartedJobsHost> _StartHostAsync(string nodeId, CancellationToken ct) =>
        _fixture.StartHostAsync(
            nodeId,
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

    private static Task<Guid> _EnqueueWithDeadlineAsync(
        StartedJobsHost host,
        DateTimeOffset deadline,
        CancellationToken ct
    )
    {
        var workflow = JobWorkflow
            .Named("peek-locked")
            .Deadline(deadline)
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });

        return host.Services.GetRequiredService<IJobScheduler>().EnqueueAsync(workflow.Build(), ct);
    }

    // Peeks while an open transaction holds the row lock lockSql takes, and fails when the peek waited for it.
    private async Task<T> _PeekWhileLockedAsync<T>(string lockSql, Guid id, Func<Task<T>> peek, CancellationToken ct)
    {
        await using var writer = (SqlConnection)_fixture.CreateConnection();
        await writer.OpenAsync(ct);
        await using var transaction = (SqlTransaction)
            await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var command = writer.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table names with a parameterized id.
        command.CommandText = $"{lockSql} SELECT @@ROWCOUNT;";
#pragma warning restore CA2100
        command.Parameters.AddWithValue("@id", id);
        (await command.ExecuteScalarAsync(ct)).Should().Be(1, "the transaction must hold exactly the row under test");

        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var read = peek();
        var blocked = _WaitUntilBlockedByAsync(writer.ServerProcessId, watch.Token);
        var waited = await Task.WhenAny(read, blocked) == blocked;

        // Ends the watch, and lets a read that waited finish before the assertion reports it.
        await watch.CancelAsync();
        await transaction.RollbackAsync(ct);
        var result = await read;
        waited.Should().BeFalse("a peek that waits for a locked row deadlocks with the job start that holds it");

        return result;
    }

    private Task _WaitUntilBlockedByAsync(int blockingSpid, CancellationToken ct) =>
        Eventually.UntilAsync(
            async token =>
            {
                await using var monitor = (SqlConnection)_fixture.CreateConnection();
                await monitor.OpenAsync(token);
                await using var command = monitor.CreateCommand();
                command.CommandText =
                    "SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = @spid AND wait_type LIKE 'LCK_M_%';";
                command.Parameters.AddWithValue("@spid", blockingSpid);
                return Convert.ToInt32(await command.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) > 0;
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct,
            conditionExpression: "the peek to wait for the open transaction's lock"
        );
}
