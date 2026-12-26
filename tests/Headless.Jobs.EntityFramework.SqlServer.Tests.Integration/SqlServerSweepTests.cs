// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Proves that no cleanup search waits for a row another transaction has locked, with READ_COMMITTED_SNAPSHOT off.
/// </summary>
/// <remarks>
/// A retry or a requeue locks the finished run's row and then the index entry the cleanup reads. A cleanup that holds the
/// entry while it waits for the row deadlocks with it, and SQL Server ends the cleanup's pass with error 1205. Each test
/// takes the two locks in that order, with the search in between.
/// </remarks>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerSweepTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerSweepTestsBase<SqlServerJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task workflow_purge_skips_a_workflow_a_retry_has_locked()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-workflow", ct);
        var lockedId = await SeedExpiredWorkflowAsync(host, Past, ct);
        var laterId = await SeedExpiredWorkflowAsync(host, Past.AddMinutes(1), ct);

        var purged = await SweepWhileLockedAsync(
            "[headless].[WorkflowInstances]",
            lockedId,
            lockRow: "[Revision] = [Revision]",
            moveIndexEntry: "[Status] = 'Running', [PurgeAfter] = NULL",
            () => host.Persistence.PurgeExpiredWorkflowsAsync(50, ct),
            ct
        );

        purged.PurgedWorkflowIds.Should().Equal(laterId);
        var next = await host.Persistence.PurgeExpiredWorkflowsAsync(50, ct);
        next.PurgedWorkflowIds.Should().Equal([lockedId], "the next pass finds the workflow that was locked");
    }

    [Fact]
    public async Task finished_job_purge_skips_a_job_a_requeue_has_locked()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-job", ct);
        var lockedId = await SeedFinishedJobAsync(Past, ct);
        await SeedFinishedJobAsync(Past.AddMinutes(1), ct);

        var purged = await SweepWhileLockedAsync(
            Fixture.QualifiedTimeJobsTable,
            lockedId,
            lockRow: "[RetryCount] = [RetryCount]",
            moveIndexEntry: "[Status] = 'Idle', [ExecutedAt] = NULL",
            () => host.Persistence.PurgeFinishedJobsAsync(FinishedRuns, ct),
            ct
        );

        purged.PurgedTimeJobs.Should().Be(1);
        (await host.Persistence.GetTimeJobByIdAsync(lockedId, ct)).Should().NotBeNull();
        (await host.Persistence.PurgeFinishedJobsAsync(FinishedRuns, ct)).PurgedTimeJobs.Should().Be(1);
    }

    [Fact]
    public async Task finished_occurrence_purge_skips_an_occurrence_a_requeue_has_locked()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-occurrence", ct);
        var (_, lockedId) = await SeedFinishedOccurrencesAsync(ct);
        await SeedFinishedOccurrencesAsync(ct);

        var purged = await SweepWhileLockedAsync(
            Fixture.QualifiedCronJobOccurrencesTable,
            lockedId,
            lockRow: "[RetryCount] = [RetryCount]",
            moveIndexEntry: "[Status] = 'Idle', [ExecutedAt] = NULL",
            () => host.Persistence.PurgeFinishedJobsAsync(FinishedRuns, ct),
            ct
        );

        purged.PurgedCronJobOccurrences.Should().Be(1);
        (await host.Persistence.PurgeFinishedJobsAsync(FinishedRuns, ct)).PurgedCronJobOccurrences.Should().Be(1);
    }

    [Fact]
    public async Task finished_occurrence_purge_skips_the_occurrences_of_a_locked_definition()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-definition", ct);
        var (lockedDefinitionId, _) = await SeedFinishedOccurrencesAsync(ct);
        await SeedFinishedOccurrencesAsync(ct);

        var purged = await SweepWhileLockedAsync(
            Fixture.QualifiedCronJobsTable,
            lockedDefinitionId,
            lockRow: "[ScheduleRevision] = [ScheduleRevision]",
            moveIndexEntry: "[NextDueAt] = DATEADD(second, 1, [NextDueAt])",
            () => host.Persistence.PurgeFinishedJobsAsync(FinishedRuns, ct),
            ct
        );

        purged.PurgedCronJobOccurrences.Should().Be(1);
        (await host.Persistence.PurgeFinishedJobsAsync(FinishedRuns, ct)).PurgedCronJobOccurrences.Should().Be(1);
    }
}

/// <summary>
/// The sweeps that behave the same with READ_COMMITTED_SNAPSHOT on and off: a delete locks the rows it finds either way.
/// </summary>
public abstract class SqlServerSweepTestsBase<TFixture>(TFixture fixture) : TestBase
    where TFixture : SqlServerJobsCoordinationFixture
{
    protected static readonly DateTimeOffset Past = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    protected static readonly FinishedJobPurgeRequest FinishedRuns = new()
    {
        SucceededRetention = TimeSpan.FromDays(1),
        MaxBatchSize = 10,
        MaxBatches = 1,
    };

    protected TFixture Fixture => fixture;

    [Fact]
    public async Task idempotency_sweep_skips_a_reservation_an_enqueue_has_locked()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-reservation", ct);
        var lockedId = await _SeedExpiredReservationAsync(host, ct);
        await _SeedExpiredReservationAsync(host, ct);

        var deleted = await SweepWhileLockedAsync(
            await _TableAsync<JobIdempotencyReservationEntity>(host, ct),
            lockedId,
            lockRow: "[UpdatedAt] = [UpdatedAt]",
            moveIndexEntry: "[ExpiresAt] = DATEADD(year, 90, [ExpiresAt])",
            () => host.Persistence.DeleteExpiredIdempotencyReservationsAsync(ct),
            ct,
            key: "JobId"
        );

        deleted.Should().Be(1);
        (await host.Persistence.DeleteExpiredIdempotencyReservationsAsync(ct)).Should().Be(1);
    }

    [Fact]
    public async Task signal_key_sweep_skips_a_reply_another_transaction_has_locked()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-signal", ct);
        var lockedId = await _SeedExpiredReplyAsync(host, ct);
        await _SeedExpiredReplyAsync(host, ct);

        var swept = await SweepWhileLockedAsync(
            await _TableAsync<JobSignalKeyEntity>(host, ct),
            lockedId,
            lockRow: "[PayloadVersion] = [PayloadVersion]",
            moveIndexEntry: "[EarlyReplyExpiresAt] = DATEADD(year, 90, [EarlyReplyExpiresAt])",
            () => host.Persistence.SweepExpiredSignalKeysAsync(10, ct),
            ct
        );

        swept.ExpiredUnmatchedReplies.Should().ContainSingle();
        (await host.Persistence.SweepExpiredSignalKeysAsync(10, ct)).ExpiredUnmatchedReplies.Should().ContainSingle();
    }

    [Fact]
    public async Task sweeps_run_on_a_pooled_connection_an_earlier_transaction_left_serializable()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-serializable", ct);
        await SeedExpiredWorkflowAsync(host, Past, ct);
        await SeedFinishedJobAsync(Past, ct);
        await SeedFinishedOccurrencesAsync(ct);
        await _SeedExpiredReservationAsync(host, ct);
        await _SeedExpiredReplyAsync(host, ct);
        var store = host.Persistence;

        await _LeavePooledConnectionSerializableAsync(host, ct);
        (await store.PurgeExpiredWorkflowsAsync(50, ct)).PurgedCount.Should().Be(1);

        await _LeavePooledConnectionSerializableAsync(host, ct);
        (await store.PurgeFinishedJobsAsync(FinishedRuns, ct))
            .Should()
            .Be(new FinishedJobPurgeResult { PurgedTimeJobs = 1, PurgedCronJobOccurrences = 1 });

        await _LeavePooledConnectionSerializableAsync(host, ct);
        (await store.DeleteExpiredIdempotencyReservationsAsync(ct)).Should().Be(1);

        await _LeavePooledConnectionSerializableAsync(host, ct);
        (await store.SweepExpiredSignalKeysAsync(10, ct)).ExpiredUnmatchedReplies.Should().ContainSingle();
    }

    protected Task<StartedJobsHost> StartHostAsync(string nodeId, CancellationToken ct) =>
        fixture.StartHostAsync(
            nodeId,
            configureJobs: static jobs => jobs.AddModule<CompensationTestModule>(),
            runBackgroundServices: false,
            cancellationToken: ct
        );

    protected static async Task<Guid> SeedExpiredWorkflowAsync(
        StartedJobsHost host,
        DateTimeOffset purgeAfter,
        CancellationToken ct
    )
    {
        var id = Guid.NewGuid();
        await _AddAsync(
            host,
            new JobWorkflowInstanceEntity
            {
                Id = id,
                Name = "sweep",
                RootFunction = "sweep",
                Status = JobWorkflowStatus.Failed,
                RetentionSeconds = 60,
                CreatedAt = Past,
                CompletedAt = Past,
                PurgeAfter = purgeAfter,
                ChangedAt = Past,
            },
            ct
        );

        return id;
    }

    protected async Task<Guid> SeedFinishedJobAsync(DateTimeOffset executedAt, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(id, "sweep", (int)JobStatus.Succeeded, null, ct);
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [ExecutedAt] = @executedAt WHERE [Id] = @id;",
            ct,
            ("@executedAt", executedAt),
            ("@id", id)
        );

        return id;
    }

    // One cron definition with an expired occurrence and a later run, without which the purge keeps the expired one.
    protected async Task<(Guid DefinitionId, Guid ExpiredId)> SeedFinishedOccurrencesAsync(CancellationToken ct)
    {
        var definitionId = Guid.NewGuid();
        var expiredId = Guid.NewGuid();
        await fixture.SeedCronJobAsync(definitionId, "sweep", "0 0 * * * *", NodeDeathPolicy.Retry, ct);
        foreach (var (id, scheduledAt) in new[] { (expiredId, Past), (Guid.NewGuid(), Past.AddHours(1)) })
        {
            await fixture.SeedCronOccurrenceAsync(
                id,
                definitionId,
                (int)JobStatus.Succeeded,
                null,
                NodeDeathPolicy.Retry,
                null,
                scheduledAt,
                ct
            );
        }

        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedCronJobOccurrencesTable} SET [ExecutedAt] = [ScheduledAt] WHERE [Id] = @id;",
            ct,
            ("@id", expiredId)
        );

        return (definitionId, expiredId);
    }

    /// <summary>
    /// Runs the sweep while an open transaction holds the row, and fails when the sweep waited for it. A sweep that waits
    /// meets the transaction's index write next, which is the deadlock.
    /// </summary>
    protected async Task<T> SweepWhileLockedAsync<T>(
        string table,
        Guid id,
        string lockRow,
        string moveIndexEntry,
        Func<Task<T>> sweep,
        CancellationToken ct,
        string key = "Id"
    )
    {
        await using var writer = (SqlConnection)fixture.CreateConnection();
        await writer.OpenAsync(ct);
        await using var transaction = (SqlTransaction)
            await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await updateAsync(lockRow);

        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = sweep();
        var blocked = _WaitUntilBlockedByAsync(writer.ServerProcessId, watch.Token);
        var waiting = await Task.WhenAny(running, blocked) == blocked ? await blocked : null;
        await watch.CancelAsync();
        await updateAsync(moveIndexEntry);
        await transaction.RollbackAsync(ct);

        // Throws error 1205 when the sweep lost the deadlock and does not try again.
        var result = await running;
        waiting.Should().BeNull("a sweep that waits for a locked row deadlocks with the transaction that holds it");

        return result;

        async Task updateAsync(string assignments)
        {
            await using var command = writer.CreateCommand();
            command.Transaction = transaction;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table names with a parameterized id.
            command.CommandText = $"UPDATE {table} SET {assignments} WHERE [{key}] = @id;";
#pragma warning restore CA2100
            command.Parameters.AddWithValue("@id", id);
            (await command.ExecuteNonQueryAsync(ct))
                .Should()
                .Be(1, "the transaction must hold exactly the row under test");
        }
    }

    private static async Task<Guid> _SeedExpiredReservationAsync(StartedJobsHost host, CancellationToken ct)
    {
        var jobId = Guid.NewGuid();
        await _AddAsync(
            host,
            new JobIdempotencyReservationEntity
            {
                ScopeKey = "sweep",
                Function = "sweep",
                ContractVersion = "1",
                IdempotencyKey = jobId.ToString("N"),
                JobId = jobId,
                ExpiresAt = Past,
                CreatedAt = Past,
                UpdatedAt = Past,
            },
            ct
        );

        return jobId;
    }

    private static async Task<Guid> _SeedExpiredReplyAsync(StartedJobsHost host, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await _AddAsync(
            host,
            new JobSignalKeyEntity
            {
                Id = id,
                ScopeKey = "sweep",
                SignalName = "sweep",
                Occurrence = id.ToString("N"),
                State = JobSignalKeyState.Unmatched,
                ReceivedAt = Past,
                EarlyReplyExpiresAt = Past,
            },
            ct
        );

        return id;
    }

    private static async Task _AddAsync(StartedJobsHost host, object row, CancellationToken ct)
    {
        await using var db = await _CreateDbContextAsync(host, ct);
        db.Add(row);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<string> _TableAsync<TEntity>(StartedJobsHost host, CancellationToken ct)
    {
        await using var db = await _CreateDbContextAsync(host, ct);
        var entity = db.Model.FindEntityType(typeof(TEntity))!;

        return $"[{entity.GetSchema()}].[{entity.GetTableName()}]";
    }

    // The pool hands the connection it got back last to the next statement, and keeps the session's isolation level. The
    // transaction runs through the store's context, because EF Core's connections have a pool of their own.
    private static async Task _LeavePooledConnectionSerializableAsync(StartedJobsHost host, CancellationToken ct)
    {
        await using var db = await _CreateDbContextAsync(host, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await transaction.CommitAsync(ct);
    }

    private static Task<JobsDbContext> _CreateDbContextAsync(StartedJobsHost host, CancellationToken ct) =>
        host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>().CreateDbContextAsync(ct);

    // Returns the statement that waits, so a failure names it.
    private async Task<string?> _WaitUntilBlockedByAsync(int blockingSpid, CancellationToken ct)
    {
        string? statement = null;
        await Eventually.UntilAsync(
            async token =>
            {
                await using var monitor = (SqlConnection)fixture.CreateConnection();
                await monitor.OpenAsync(token);
                await using var command = monitor.CreateCommand();
                command.CommandText = """
                    SELECT TOP (1) CONCAT(w.wait_type, N' ', w.resource_description, N': ', t.text)
                    FROM sys.dm_os_waiting_tasks w
                    JOIN sys.dm_exec_requests r ON r.session_id = w.session_id
                    CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t
                    WHERE w.blocking_session_id = @spid AND w.wait_type LIKE 'LCK_M_%';
                    """;
                command.Parameters.AddWithValue("@spid", blockingSpid);
                statement = await command.ExecuteScalarAsync(token) as string;
                return statement is not null;
            },
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(20),
            cancellationToken: ct,
            conditionExpression: "the sweep to wait for the open transaction's lock"
        );

        return statement;
    }
}
