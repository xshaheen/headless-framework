// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Globalization;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Internal;
using Headless.Sql.SqlServer;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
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
            lockRow: "[Revision] = [Revision] + 1",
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
            lockRow: "[RetryCount] = [RetryCount] + 1",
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
            lockRow: "[RetryCount] = [RetryCount] + 1",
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
            lockRow: "[ScheduleRevision] = [ScheduleRevision] + 1",
            moveIndexEntry: "[NextDueAt] = DATEADD(second, 1, [NextDueAt])",
            () => host.Persistence.PurgeFinishedJobsAsync(FinishedRuns, ct),
            ct
        );

        purged.PurgedCronJobOccurrences.Should().Be(1);
        (await host.Persistence.PurgeFinishedJobsAsync(FinishedRuns, ct)).PurgedCronJobOccurrences.Should().Be(1);
    }

    [Fact]
    public async Task active_owner_read_skips_a_run_another_transaction_has_locked()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-owners", ct);
        var jobId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        const int running = (int)JobStatus.InProgress;
        await Fixture.SeedTimeJobAsync(jobId, "sweep", running, "job-owner", ct, lockedUntil: Future);
        await Fixture.SeedCronJobAsync(definitionId, "sweep", "0 0 * * * *", NodeDeathPolicy.Retry, ct);
        await Fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            definitionId,
            running,
            "occurrence-owner",
            NodeDeathPolicy.Retry,
            Future,
            Past,
            ct
        );

        (await readWhileLockedAsync(Fixture.QualifiedTimeJobsTable, jobId)).Should().Equal("occurrence-owner");
        (await readWhileLockedAsync(Fixture.QualifiedCronJobOccurrencesTable, occurrenceId))
            .Should()
            .Equal("job-owner");
        (await host.Persistence.GetActiveOwnerIdsAsync(ct)).Should().BeEquivalentTo("job-owner", "occurrence-owner");

        Task<string[]> readWhileLockedAsync(string table, Guid id) =>
            SweepWhileLockedAsync(
                table,
                id,
                lockRow: "[RetryCount] = [RetryCount] + 1",
                moveIndexEntry: "[Status] = 'Succeeded'",
                () => host.Persistence.GetActiveOwnerIdsAsync(ct),
                ct
            );
    }

    [Fact]
    public async Task a_pooled_connection_left_at_snapshot_still_skips_a_locked_row()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-snapshot", ct);
        await AllowSnapshotIsolationAsync(ct);
        var jobId = Guid.NewGuid();
        await Fixture.SeedTimeJobAsync(jobId, "sweep", (int)JobStatus.InProgress, "job-owner", ct, lockedUntil: Future);
        var reservationId = await SeedExpiredReservationAsync(host, ct);

        var owners = await SweepWhileLockedAsync(
            Fixture.QualifiedTimeJobsTable,
            jobId,
            lockRow: "[RetryCount] = [RetryCount] + 1",
            moveIndexEntry: "[Status] = 'Succeeded'",
            () =>
                RunOnConnectionLeftAtAsync(
                    host,
                    IsolationLevel.Snapshot,
                    () => host.Persistence.GetActiveOwnerIdsAsync(ct),
                    ct
                ),
            ct
        );
        var deleted = await SweepWhileLockedAsync(
            Tables.IdempotencyReservations.Sql,
            reservationId,
            lockRow: "[UpdatedAt] = DATEADD(second, 1, [UpdatedAt])",
            moveIndexEntry: "[ExpiresAt] = DATEADD(year, 90, [ExpiresAt])",
            () =>
                RunOnConnectionLeftAtAsync(
                    host,
                    IsolationLevel.Snapshot,
                    () => host.Persistence.DeleteExpiredIdempotencyReservationsAsync(ct),
                    ct
                ),
            ct,
            key: "JobId"
        );

        owners.Should().BeEmpty("the read uses locks, not the snapshot, so it sees the lock and skips the row");
        deleted.Should().Be(0);
    }
}

/// <summary>
/// The sweeps that behave the same with READ_COMMITTED_SNAPSHOT on and off: a delete locks the rows it finds either way.
/// </summary>
public abstract class SqlServerSweepTestsBase<TFixture>(TFixture fixture) : TestBase
    where TFixture : SqlServerJobsCoordinationFixture
{
    private protected static readonly JobsRelationalTables Tables = new(
        SqlServerDialect.Instance,
        HeadlessStorageDefaults.Schema
    );

    protected static readonly DateTimeOffset Past = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    protected static readonly DateTimeOffset Future = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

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
        var lockedId = await SeedExpiredReservationAsync(host, ct);
        await SeedExpiredReservationAsync(host, ct);

        var deleted = await SweepWhileLockedAsync(
            Tables.IdempotencyReservations.Sql,
            lockedId,
            lockRow: "[UpdatedAt] = DATEADD(second, 1, [UpdatedAt])",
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
            Tables.SignalKeys.Sql,
            lockedId,
            lockRow: "[PayloadVersion] = N'locked'",
            moveIndexEntry: "[EarlyReplyExpiresAt] = DATEADD(year, 90, [EarlyReplyExpiresAt])",
            () => host.Persistence.SweepExpiredSignalKeysAsync(10, ct),
            ct
        );

        swept.ExpiredUnmatchedReplies.Should().ContainSingle();
        (await host.Persistence.SweepExpiredSignalKeysAsync(10, ct)).ExpiredUnmatchedReplies.Should().ContainSingle();
    }

    [Theory]
    [InlineData(RunCondition.OnSuccess)]
    [InlineData(RunCondition.InProgress)]
    public async Task stranded_child_sweep_skips_a_child_another_transaction_has_locked(RunCondition runCondition)
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-stranded", ct);
        var parentId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(parentId, "sweep", (int)JobStatus.Succeeded, null, ct);
        var lockedId = await _SeedStrandedChildAsync(host, parentId, runCondition, ct);
        Guid[] freeIds =
        [
            await _SeedStrandedChildAsync(host, parentId, runCondition, ct),
            await _SeedStrandedChildAsync(host, parentId, runCondition, ct),
        ];

        // Skipping an in-progress child skips its subtree, which must not wait for the locked child either.
        Guid[] grandchildIds =
            runCondition is RunCondition.InProgress
                ? [await _SeedChildAsync(host, freeIds[0], ct), await _SeedChildAsync(host, freeIds[1], ct)]
                : [];

        await SweepWhileLockedAsync(
            fixture.QualifiedTimeJobsTable,
            lockedId,
            lockRow: "[RetryCount] = [RetryCount] + 1",
            moveIndexEntry: "[Status] = 'Idle'",
            () => _SettleStrandedAsync(host, ct),
            ct
        );

        foreach (var freeId in freeIds)
        {
            (await isSettledAsync(freeId)).Should().BeTrue();
        }

        (await isSettledAsync(lockedId)).Should().BeFalse("the sweep leaves a locked child to the next one");

        foreach (var grandchildId in grandchildIds)
        {
            (await host.Persistence.GetTimeJobByIdAsync(grandchildId, ct))!.Status.Should().Be(JobStatus.Skipped);
        }

        await _SettleStrandedAsync(host, ct);
        (await isSettledAsync(lockedId)).Should().BeTrue();

        // A gated child is handed back with a schedule, and an in-progress one whose parent has ended is skipped.
        async Task<bool> isSettledAsync(Guid id)
        {
            var child = (await host.Persistence.GetTimeJobByIdAsync(id, ct))!;

            return runCondition == RunCondition.InProgress
                ? child.Status == JobStatus.Skipped
                : child.ScheduledAt != null;
        }
    }

    [Theory]
    [InlineData(RunCondition.OnSuccess)]
    [InlineData(RunCondition.InProgress)]
    public async Task stranded_child_sweep_skips_a_child_whose_parent_another_transaction_has_locked(
        RunCondition runCondition
    )
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-stranded-parent", ct);
        var parentId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(parentId, "sweep", (int)JobStatus.Succeeded, null, ct);
        var childId = await _SeedStrandedChildAsync(host, parentId, runCondition, ct);
        var provider = (RelationalJobPersistenceProvider)host.Persistence;
        await using var writer = (SqlConnection)fixture.CreateConnection();
        await writer.OpenAsync(ct);
        await using var transaction = (SqlTransaction)
            await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var lockParent = writer.CreateCommand();
        lockParent.Transaction = transaction;

        // Locked after the sweep has read the parent, as a retry that takes the parent before the child would. The value
        // has to change: SQL Server may let a read pass the lock of an update that changes nothing.
        provider.OnBeforeSettleStrandedUntimedChildrenAsync = async () =>
        {
            provider.OnBeforeSettleStrandedUntimedChildrenAsync = null;
#pragma warning disable CA2100 // Test SQL built from a fixture-qualified table name with a parameterized id.
            lockParent.CommandText =
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET [RetryCount] = [RetryCount] + 1 WHERE [Id] = @id;";
#pragma warning restore CA2100
            lockParent.Parameters.AddWithValue("@id", parentId);
            await lockParent.ExecuteNonQueryAsync(ct);
        };

        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = _SettleStrandedAsync(host, ct);
        var blocked = WaitUntilBlockedByAsync(writer.ServerProcessId, watch.Token);
        var waiting = await Task.WhenAny(running, blocked) == blocked ? await blocked : null;
        await watch.CancelAsync();
        await transaction.RollbackAsync(ct);

        await running;
        waiting.Should().BeNull("a sweep that waits for a locked parent holds its claimed children meanwhile");
        var child = (await host.Persistence.GetTimeJobByIdAsync(childId, ct))!;
        child.Status.Should().Be(JobStatus.Idle);
        child.ScheduledAt.Should().BeNull();
    }

    // Only this step of the reclaim: the steps around it read the table too, and are not under test here.
    private static async Task<bool> _SettleStrandedAsync(StartedJobsHost host, CancellationToken ct)
    {
        var provider = (RelationalJobPersistenceProvider)host.Persistence;
        var storage = host.Services.GetRequiredService<RelationalJobsStorage>();
        await using var connection = storage.CreateConnection();
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var session = new JobsSession(connection, transaction, storage.Tables, storage.CommandTimeoutSeconds);
        await provider.SettleStrandedUntimedChildrenAsync(session, []);
        await transaction.CommitAsync(ct);

        return true;
    }

    // A never-claimed child waiting for its parent.
    private async Task<Guid> _SeedChildAsync(StartedJobsHost host, Guid parentId, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(id, "sweep", (int)JobStatus.Idle, null, ct);
        await using var db = await _CreateDbContextAsync(host, ct);
        await db.Set<TimeJobEntity>()
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ParentId, parentId), ct);

        return id;
    }

    // Untimed and idle under its parent, still carrying a lease nobody holds.
    private async Task<Guid> _SeedStrandedChildAsync(
        StartedJobsHost host,
        Guid parentId,
        RunCondition runCondition,
        CancellationToken ct
    )
    {
        var id = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(id, "sweep", (int)JobStatus.Idle, null, ct);
        await using var db = await _CreateDbContextAsync(host, ct);
        await db.Set<TimeJobEntity>()
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(
                s =>
                    s.SetProperty(x => x.ParentId, parentId)
                        .SetProperty(x => x.RunCondition, runCondition)
                        .SetProperty(x => x.Lease.State, RowLeaseState.Revoked)
                        .SetProperty(x => x.Lease.Generation, 1L),
                ct
            );

        return id;
    }

    [Fact]
    public async Task cancelled_signal_sweep_and_workflow_purge_throw_operation_canceled_exception()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-cancel", ct);
        await _SeedExpiredReplyAsync(host, ct);
        await SeedExpiredWorkflowAsync(host, Past, ct);

        await _AssertCancelledWhileTableLockedAsync(
            Tables.SignalKeys.Sql,
            async token => _ = await host.Persistence.SweepExpiredSignalKeysAsync(10, token),
            ct
        );

        await _AssertCancelledWhileTableLockedAsync(
            Tables.WorkflowInstances.Sql,
            async token => _ = await host.Persistence.PurgeExpiredWorkflowsAsync(50, token),
            ct
        );
    }

    private async Task _AssertCancelledWhileTableLockedAsync(
        string table,
        Func<CancellationToken, Task> sweepAsync,
        CancellationToken ct
    )
    {
        await using var blocker = (SqlConnection)Fixture.CreateConnection();
        await blocker.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await blocker.BeginTransactionAsync(ct);
        int spid;
        await using (var lockCommand = blocker.CreateCommand())
        {
            lockCommand.Transaction = transaction;
            lockCommand.CommandText = $"""
                SELECT @@SPID;
                SELECT TOP (1) 1 FROM {table} WITH (TABLOCKX, HOLDLOCK);
                """;
            spid = Convert.ToInt32(
                await lockCommand.ExecuteScalarAsync(ct),
                System.Globalization.CultureInfo.InvariantCulture
            );
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sweepTask = sweepAsync(cts.Token);
        await WaitUntilBlockedByAsync(spid, ct);
        await cts.CancelAsync();

        var act = () => sweepTask;
        var ex = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        ex.InnerException.Should().BeOfType<SqlException>();

        await transaction.RollbackAsync(ct);
    }

    [Fact]
    public async Task idempotency_sweep_deletes_every_batch_around_a_locked_reservation()
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-batches", ct);
        const int unlocked = 1_500;
        var first = _ExpiredReservation(Past.AddDays(-1));
        await _AddAsync(
            host,
            [first, .. Enumerable.Range(0, unlocked).Select(static _ => _ExpiredReservation(Past))],
            ct
        );

        var deleted = await SweepWhileLockedAsync(
            Tables.IdempotencyReservations.Sql,
            first.JobId,
            lockRow: "[UpdatedAt] = DATEADD(second, 1, [UpdatedAt])",
            moveIndexEntry: "[ExpiresAt] = DATEADD(year, 90, [ExpiresAt])",
            () => host.Persistence.DeleteExpiredIdempotencyReservationsAsync(ct),
            ct,
            key: "JobId"
        );

        deleted.Should().Be(unlocked, "a batch the locked row leaves short is not the last one");
        (await host.Persistence.DeleteExpiredIdempotencyReservationsAsync(ct)).Should().Be(1);
    }

    // SQL Server refuses READPAST (error 650) at these levels unless the statement's hints lift the refusal.
    [Theory]
    [InlineData(IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task sweeps_run_on_a_pooled_connection_an_earlier_transaction_left_at(IsolationLevel level)
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("sweep-pooled", ct);
        var store = host.Persistence;
        await AllowSnapshotIsolationAsync(ct);

        await SeedExpiredWorkflowAsync(host, Past, ct);
        var workflows = await RunOnConnectionLeftAtAsync(
            host,
            level,
            () => store.PurgeExpiredWorkflowsAsync(50, ct),
            ct
        );
        workflows.PurgedCount.Should().Be(1);

        // One kind of run at a time: deleting the first kind ends a transaction, which changes the connection's level.
        await SeedFinishedJobAsync(Past, ct);
        var jobs = await RunOnConnectionLeftAtAsync(
            host,
            level,
            () => store.PurgeFinishedJobsAsync(FinishedRuns, ct),
            ct
        );
        jobs.PurgedTimeJobs.Should().Be(1);

        await SeedFinishedOccurrencesAsync(ct);
        var occurrences = await RunOnConnectionLeftAtAsync(
            host,
            level,
            () => store.PurgeFinishedJobsAsync(FinishedRuns, ct),
            ct
        );
        occurrences.PurgedCronJobOccurrences.Should().Be(1);

        await SeedExpiredReservationAsync(host, ct);
        var reservations = await RunOnConnectionLeftAtAsync(
            host,
            level,
            () => store.DeleteExpiredIdempotencyReservationsAsync(ct),
            ct
        );
        reservations.Should().Be(1);

        await _SeedExpiredReplyAsync(host, ct);
        await _SeedExpiredTombstoneAsync(host, ct);
        var swept = await RunOnConnectionLeftAtAsync(host, level, () => store.SweepExpiredSignalKeysAsync(10, ct), ct);
        swept.ExpiredUnmatchedReplies.Should().ContainSingle();
        swept.DeletedTombstones.Should().Be(1);
    }

    [Theory]
    [InlineData(IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task scheduler_reads_run_on_a_pooled_connection_an_earlier_transaction_left_at(IsolationLevel level)
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("read-pooled", ct);
        var store = host.Persistence;
        await AllowSnapshotIsolationAsync(ct);
        var jobId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(jobId, "sweep", (int)JobStatus.Idle, null, ct, scheduledAt: Future);
        await fixture.SeedCronJobAsync(definitionId, "sweep", "0 0 * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            definitionId,
            (int)JobStatus.Idle,
            null,
            NodeDeathPolicy.Retry,
            null,
            Future,
            ct
        );
        await fixture.SeedTimeJobAsync(
            Guid.NewGuid(),
            "sweep",
            (int)JobStatus.InProgress,
            "job-owner",
            ct,
            lockedUntil: Future
        );

        var earliest = await RunOnConnectionLeftAtAsync(host, level, () => store.GetEarliestTimeJobsAsync(ct), ct);
        earliest.Jobs.Select(x => x.Id).Should().Equal(jobId);

        var occurrence = await RunOnConnectionLeftAtAsync(
            host,
            level,
            () => store.GetEarliestAvailableCronOccurrenceAsync([definitionId], ct),
            ct
        );
        occurrence!.Id.Should().Be(occurrenceId);

        await _EnqueueWorkflowAsync(host, Future, ct);
        var deadline = await RunOnConnectionLeftAtAsync(host, level, () => store.GetNextWorkflowDeadlineAsync(ct), ct);
        deadline.NextWakeAt.Should().Be(Future);

        var owners = await RunOnConnectionLeftAtAsync(host, level, () => store.GetActiveOwnerIdsAsync(ct), ct);
        owners.Should().Equal("job-owner");
    }

    [Theory]
    [InlineData(IsolationLevel.Serializable)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task claims_run_on_a_pooled_connection_an_earlier_transaction_left_at(IsolationLevel level)
    {
        var ct = AbortToken;
        await using var host = await StartHostAsync("claim-pooled", ct);
        var store = host.Persistence;
        await AllowSnapshotIsolationAsync(ct);
        var jobId = Guid.NewGuid();
        var definitionId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(jobId, "sweep", (int)JobStatus.Idle, null, ct, scheduledAt: Past);
        await fixture.SeedCronJobAsync(definitionId, "sweep", "0 0 * * * *", NodeDeathPolicy.Retry, ct);
        await fixture.SeedCronOccurrenceAsync(
            occurrenceId,
            definitionId,
            (int)JobStatus.Idle,
            null,
            NodeDeathPolicy.Retry,
            null,
            Past,
            ct
        );

        var jobs = await RunOnConnectionLeftAtAsync(
            host,
            level,
            () => store.QueueTimedOutTimeJobsAsync(ct).Select(x => x.Id).ToArrayAsync(ct).AsTask(),
            ct
        );
        jobs.Should().Equal(jobId);

        var occurrences = await RunOnConnectionLeftAtAsync(
            host,
            level,
            () => store.QueueTimedOutCronJobOccurrencesAsync(ct).Select(x => x.Id).ToArrayAsync(ct).AsTask(),
            ct
        );
        occurrences.Should().Equal(occurrenceId);

        var workflowId = await _EnqueueWorkflowAsync(host, Future, ct);
        await fixture.ExecuteSqlAsync(
            "UPDATE [headless].[WorkflowInstances] SET [DeadlineAt] = @past WHERE [Id] = @id;",
            ct,
            ("@past", Past),
            ("@id", workflowId)
        );
        var completions = await RunOnConnectionLeftAtAsync(
            host,
            level,
            () => store.ClaimExpiredWorkflowCompletionsAsync(10, ct).ToArrayAsync(ct).AsTask(),
            ct
        );
        completions.Should().ContainSingle();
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
            [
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
            ],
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
    /// <param name="lockRow">
    /// The assignment that locks the row. It has to change the value, because SQL Server may let a read pass the lock of an
    /// update that changes nothing, and it must name a column no index holds, so that only the row is locked.
    /// </param>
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
        var blocked = WaitUntilBlockedByAsync(writer.ServerProcessId, watch.Token);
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

    protected static async Task<Guid> SeedExpiredReservationAsync(StartedJobsHost host, CancellationToken ct)
    {
        var reservation = _ExpiredReservation(Past);
        await _AddAsync(host, [reservation], ct);

        return reservation.JobId;
    }

    private static JobIdempotencyReservationEntity _ExpiredReservation(DateTimeOffset expiresAt)
    {
        var jobId = Guid.NewGuid();

        return new JobIdempotencyReservationEntity
        {
            ScopeKey = "sweep",
            Function = "sweep",
            ContractVersion = "1",
            IdempotencyKey = jobId.ToString("N"),
            JobId = jobId,
            ExpiresAt = expiresAt,
            CreatedAt = Past,
            UpdatedAt = Past,
        };
    }

    private static async Task<Guid> _SeedExpiredReplyAsync(StartedJobsHost host, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await _AddAsync(
            host,
            [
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
            ],
            ct
        );

        return id;
    }

    private static Task _SeedExpiredTombstoneAsync(StartedJobsHost host, CancellationToken ct)
    {
        var id = Guid.NewGuid();

        return _AddAsync(
            host,
            [
                new JobSignalKeyEntity
                {
                    Id = id,
                    ScopeKey = "sweep",
                    SignalName = "sweep",
                    Occurrence = id.ToString("N"),
                    State = JobSignalKeyState.Closed,
                    TombstoneExpiresAt = Past,
                },
            ],
            ct
        );
    }

    private static Task<Guid> _EnqueueWorkflowAsync(StartedJobsHost host, DateTimeOffset deadline, CancellationToken ct)
    {
        var workflow = JobWorkflow
            .Named("sweep")
            .Deadline(deadline)
            .Start(new CompStepArgs(Guid.NewGuid().ToString("N"), "s1", "ok"), new JobOptions { Retries = 0 });

        return host.Services.GetRequiredService<IJobScheduler>().EnqueueAsync(workflow.Build(), ct);
    }

    private static async Task _AddAsync(StartedJobsHost host, IEnumerable<object> rows, CancellationToken ct)
    {
        await using var db = await _CreateDbContextAsync(host, ct);
        db.AddRange(rows);
        await db.SaveChangesAsync(ct);
    }

    protected Task AllowSnapshotIsolationAsync(CancellationToken ct) =>
        fixture.ExecuteSqlAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON;", ct);

    // The pool hands the connection it got back last to the next statement, and keeps the session's isolation level, so
    // the transaction runs on a connection from the store's own pool.
    protected static async Task<TResult> RunOnConnectionLeftAtAsync<TResult>(
        StartedJobsHost host,
        IsolationLevel level,
        Func<Task<TResult>> run,
        CancellationToken ct
    )
    {
        var storage = host.Services.GetRequiredService<RelationalJobsStorage>();

        try
        {
            await using (var connection = (SqlConnection)storage.CreateConnection())
            {
                await connection.OpenAsync(ct);

                await using (var transaction = await connection.BeginTransactionAsync(level, ct))
                {
                    await transaction.CommitAsync(ct);
                }

                await using var left = connection.CreateCommand();
                left.CommandText =
                    "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID;";
                Convert
                    .ToInt32(await left.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture)
                    .Should()
                    .Be(level is IsolationLevel.Snapshot ? 5 : 4, "the next statement must meet this level");
            }

            return await run();
        }
        finally
        {
            // Every host of the collection shares the pool, so no later test may get a connection left at this level.
            await using var pooled = (SqlConnection)storage.CreateConnection();
            SqlConnection.ClearPool(pooled);
        }
    }

    private static Task<JobsTestDb> _CreateDbContextAsync(StartedJobsHost host, CancellationToken ct) =>
        host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(ct);

    // Returns the statement that waits, so a failure names it.
    protected async Task<string?> WaitUntilBlockedByAsync(int blockingSpid, CancellationToken ct)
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
