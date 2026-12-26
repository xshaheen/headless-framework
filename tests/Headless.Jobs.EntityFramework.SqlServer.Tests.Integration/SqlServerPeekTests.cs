// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Headless.EntityFramework.Testing;
using Headless.Jobs;
using Headless.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    private const string _Limited = JobsCoordinationFixtureExtensions.CoordinatedFunctionName;
    private readonly TFixture _fixture = fixture;

    private string _TouchTimeJobSql =>
        $"UPDATE {_fixture.QualifiedTimeJobsTable} SET [RetryCount] = [RetryCount] WHERE [Id] = @id;";

    private string _TouchCronOccurrenceSql =>
        $"UPDATE {_fixture.QualifiedCronJobOccurrencesTable} SET [RetryCount] = [RetryCount] WHERE [Id] = @id;";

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
            _TouchTimeJobSql,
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
            _TouchCronOccurrenceSql,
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

    /// <summary>
    /// The peek reads its candidate again to load it. A row locked in between is gone from the second read, and a peek that
    /// then reports nothing due lets the scheduler sleep past the next job.
    /// </summary>
    [Fact]
    public async Task time_job_peek_finds_the_next_row_when_the_earliest_is_locked_between_its_reads()
    {
        var ct = AbortToken;
        var beforeLoad = new DbCommandRaceInterceptor(JobsReadCommands.LoadsJobs);
        await using var host = await _StartHostAsync("peek-locked-between", ct, beforeLoad);
        var lockedId = await _SeedDueAsync("peek-between", _Due, ct);
        var laterId = await _SeedDueAsync("peek-between", _Due.AddSeconds(2), ct);

        await using var writer = (SqlConnection)_fixture.CreateConnection();
        SqlTransaction? transaction = null;
        beforeLoad.Arm(async token => transaction = await _LockAsync(writer, _TouchTimeJobSql, lockedId, token));

        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);

        beforeLoad.Fired.Should().BeTrue();
        await transaction!.RollbackAsync(ct);
        peek.Jobs.Select(x => x.Id).Should().Equal(readsLastCommittedRow ? lockedId : laterId);
    }

    /// <summary>
    /// With a cluster limit set, the peek first counts the function's live runs, and those are the rows whose start it can
    /// deadlock with. The count may miss a locked run, but the claim must not: it waits for the run and leases nothing, so a
    /// count that is too low costs one poll and the scheduler does not spin.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task cluster_limit_count_skips_a_locked_run_and_the_claim_still_waits_for_it(bool heldByCronOccurrence)
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("peek-locked-limit", ct);
        var runId = Guid.NewGuid();
        if (heldByCronOccurrence)
        {
            var definitionId = Guid.NewGuid();
            await _fixture.SeedCronJobAsync(definitionId, _Limited, "0 0 * * * *", NodeDeathPolicy.Retry, ct);
            await _fixture.SeedCronOccurrenceAsync(
                runId,
                definitionId,
                (int)JobStatus.InProgress,
                "other-node@1",
                NodeDeathPolicy.Retry,
                lockedUntil: FixedInstants.FarFuture,
                scheduledAt: FixedInstants.LongPast,
                ct
            );
            await _fixture.ExecuteSqlAsync(
                $"UPDATE {_fixture.QualifiedCronJobOccurrencesTable} SET [Function] = @function WHERE [Id] = @id;",
                ct,
                ("@function", _Limited),
                ("@id", runId)
            );
        }
        else
        {
            await _fixture.SeedTimeJobAsync(
                runId,
                _Limited,
                (int)JobStatus.InProgress,
                "other-node@1",
                ct,
                lockedUntil: FixedInstants.FarFuture
            );
        }

        var limitedId = await _SeedDueAsync(_Limited, _Due, ct);
        var laterId = await _SeedDueAsync("peek-unlimited", _Due.AddHours(1), ct);
        var overdueId = await _SeedDueAsync(_Limited, FixedInstants.LongPast, ct);
        var overdue = await host.Persistence.GetTimeJobsAsync(x => x.Id == overdueId, ct);
        var lockRunSql = heldByCronOccurrence ? _TouchCronOccurrenceSql : _TouchTimeJobSql;

        var lockedPeek = await _PeekWhileLockedAsync(
            lockRunSql,
            runId,
            () => host.Persistence.GetEarliestTimeJobsAsync(ct),
            ct
        );
        var (claimed, claimWaited) = await _RunWhileLockedAsync(
            lockRunSql,
            runId,
            () => host.Persistence.QueueTimeJobsAsync(overdue, ct).ToArrayAsync(ct).AsTask(),
            ct
        );
        var nextPeek = await host.Persistence.GetEarliestTimeJobsAsync(ct);

        lockedPeek.Jobs.Select(x => x.Id).Should().Equal(readsLastCommittedRow ? laterId : limitedId);
        claimWaited.Should().Be(!readsLastCommittedRow);
        claimed.Should().BeEmpty();
        nextPeek.Jobs.Select(x => x.Id).Should().Equal(laterId);
    }

    /// <summary>
    /// A join or a workflow's end is ready once no other job of its group is unfinished. A check that skips a locked member
    /// would call the group finished and run the job too early, so the check has to wait for the member.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task time_job_peek_does_not_offer_a_group_job_while_an_unfinished_member_is_locked(bool isWorkflowEnd)
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("peek-locked-member", ct);
        var laterId = await _SeedDueAsync("peek-group", _Due.AddHours(1), ct);
        var (groupJobId, memberId) = isWorkflowEnd ? await _SeedWorkflowEndAsync(host, ct) : await _SeedJoinAsync(ct);

        var (peek, waited) = await _RunWhileLockedAsync(
            _TouchTimeJobSql,
            memberId,
            () => host.Persistence.GetEarliestTimeJobsAsync(ct),
            ct
        );
        await _SetStatusAsync(memberId, JobStatus.Succeeded, ct);
        var finishedPeek = await host.Persistence.GetEarliestTimeJobsAsync(ct);

        peek.Jobs.Select(x => x.Id).Should().Equal(laterId);
        waited.Should().Be(!readsLastCommittedRow);
        finishedPeek.Jobs.Select(x => x.Id).Should().Equal([groupJobId], "the finished member alone held the job back");
    }

    /// <summary>The peek hands a whole chain to the run, so a chain without its locked job would leave that job behind.</summary>
    [Fact]
    public async Task time_job_peek_returns_a_chain_with_its_locked_descendant()
    {
        var ct = AbortToken;
        await using var host = await _StartHostAsync("peek-locked-child", ct);
        var rootId = await _SeedDueAsync("peek-chain", _Due, ct);
        var childId = await _SeedDueAsync("peek-chain", scheduledAt: null, ct);
        await _fixture.ExecuteSqlAsync(
            $"UPDATE {_fixture.QualifiedTimeJobsTable} SET [ParentId] = @parentId, [RunCondition] = 'OnSuccess' WHERE [Id] = @id;",
            ct,
            ("@parentId", rootId),
            ("@id", childId)
        );

        var (peek, waited) = await _RunWhileLockedAsync(
            _TouchTimeJobSql,
            childId,
            () => host.Persistence.GetEarliestTimeJobsAsync(ct),
            ct
        );

        var root = peek.Jobs.Should().ContainSingle().Which;
        root.Id.Should().Be(rootId);
        root.Children.Select(x => x.Id).Should().Equal(childId);
        waited.Should().Be(!readsLastCommittedRow);
    }

    /// <summary>
    /// The pool keeps a session's isolation level, and SQL Server refuses to skip locked rows under a serializable one, so
    /// a peek that names no level of its own would fail on such a connection.
    /// </summary>
    [Theory]
    [InlineData(nameof(IJobPersistenceProvider<,>.GetEarliestTimeJobsAsync))]
    [InlineData(nameof(IJobPersistenceProvider<,>.GetEarliestAvailableCronOccurrenceAsync))]
    [InlineData(nameof(IJobPersistenceProvider<,>.GetNextWorkflowDeadlineAsync))]
    public async Task peek_runs_on_a_pooled_connection_an_earlier_transaction_left_serializable(string peek)
    {
        var ct = AbortToken;
        var isolation = new _SessionIsolationInterceptor();
        await using var host = await _StartHostAsync("peek-serializable", ct, isolation);

        // The pool hands the connection it got back last to the next peek. The transaction runs through the store's
        // context, because EF Core's connections have a pool of their own.
        var factory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);

        try
        {
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
            {
                await transaction.CommitAsync(ct);
            }

            isolation.Start();
            Task read = peek switch
            {
                nameof(host.Persistence.GetEarliestTimeJobsAsync) => host.Persistence.GetEarliestTimeJobsAsync(ct),
                nameof(host.Persistence.GetEarliestAvailableCronOccurrenceAsync) =>
                    host.Persistence.GetEarliestAvailableCronOccurrenceAsync([], ct),
                nameof(host.Persistence.GetNextWorkflowDeadlineAsync) => host.Persistence.GetNextWorkflowDeadlineAsync(
                    ct
                ),
                _ => throw new ArgumentOutOfRangeException(nameof(peek), peek, null),
            };
            await read;
        }
        finally
        {
            // Every host of this class shares the pool, and a test that got the serializable connection would wait for a
            // lock where read committed snapshot isolation reads past it.
            SqlConnection.ClearPool((SqlConnection)db.Database.GetDbConnection());
        }

        isolation.Levels.Should().NotBeEmpty().And.OnlyContain(level => level == IsolationLevel.Serializable);
    }

    private Task<StartedJobsHost> _StartHostAsync(
        string nodeId,
        CancellationToken ct,
        IInterceptor? interceptor = null
    ) =>
        _fixture.StartHostAsync(
            nodeId,
            interceptor: interceptor,
            configureJobs: static jobs =>
                jobs.AddModule<CompensationTestModule>().Tune(_Limited, static job => job.ClusterConcurrency(1)),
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

    private async Task<Guid> _SeedDueAsync(string function, DateTimeOffset? scheduledAt, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        await _fixture.SeedTimeJobAsync(id, function, (int)JobStatus.Idle, null, ct, scheduledAt: scheduledAt);

        return id;
    }

    // A join due at _Due, and the branch that still runs.
    private async Task<(Guid GroupJobId, Guid MemberId)> _SeedJoinAsync(CancellationToken ct)
    {
        var joinId = await _SeedDueAsync("peek-join", _Due, ct);
        var branchId = await _SeedDueAsync("peek-branch", scheduledAt: null, ct);
        await _SetStatusAsync(branchId, JobStatus.InProgress, ct);
        await _fixture.ExecuteSqlAsync(
            $"UPDATE {_fixture.QualifiedTimeJobsTable} SET [JoinPolicy] = 'AllCompleted' WHERE [Id] = @joinId; "
                + $"UPDATE {_fixture.QualifiedTimeJobsTable} SET [JoinId] = @joinId WHERE [Id] = @branchId;",
            ct,
            ("@joinId", joinId),
            ("@branchId", branchId)
        );

        return (joinId, branchId);
    }

    // The job that ends a workflow, due at _Due, and the workflow's step that still runs.
    private async Task<(Guid GroupJobId, Guid MemberId)> _SeedWorkflowEndAsync(
        StartedJobsHost host,
        CancellationToken ct
    )
    {
        var workflowId = await _EnqueueWithDeadlineAsync(host, _Due.AddDays(1), ct);
        var endId = await _WorkflowJobIdAsync(host, workflowId, isWorkflowEnd: true, ct);
        var stepId = await _WorkflowJobIdAsync(host, workflowId, isWorkflowEnd: false, ct);
        await _SetStatusAsync(stepId, JobStatus.InProgress, ct);
        await _fixture.ExecuteSqlAsync(
            $"UPDATE {_fixture.QualifiedTimeJobsTable} SET [ScheduledAt] = @due WHERE [Id] = @id;",
            ct,
            ("@due", _Due),
            ("@id", endId)
        );

        return (endId, stepId);
    }

    private static async Task<Guid> _WorkflowJobIdAsync(
        StartedJobsHost host,
        Guid workflowId,
        bool isWorkflowEnd,
        CancellationToken ct
    )
    {
        // The store's own reads leave the job that ends a workflow out.
        var factory = host.Services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var db = await factory.CreateDbContextAsync(ct);

        return await db.Set<TimeJobEntity>()
            .Where(x => x.WorkflowId == workflowId)
            .Where(x => x.Function == JobContract.WorkflowCompletionFunction == isWorkflowEnd)
            .Select(x => x.Id)
            .SingleAsync(ct);
    }

    private Task _SetStatusAsync(Guid id, JobStatus status, CancellationToken ct) =>
        _fixture.ExecuteSqlAsync(
            $"UPDATE {_fixture.QualifiedTimeJobsTable} SET [Status] = @status WHERE [Id] = @id;",
            ct,
            ("@status", status.ToString()),
            ("@id", id)
        );

    // Peeks while an open transaction holds the row lock lockSql takes, and fails when the peek waited for it.
    private async Task<T> _PeekWhileLockedAsync<T>(string lockSql, Guid id, Func<Task<T>> peek, CancellationToken ct)
    {
        var (result, waited) = await _RunWhileLockedAsync(lockSql, id, peek, ct);
        waited.Should().BeFalse("a peek that waits for a locked row deadlocks with the job start that holds it");

        return result;
    }

    // Runs the operation while an open transaction holds the row lock lockSql takes, and rolls that transaction back once
    // the operation has finished or waits for it.
    private async Task<(T Result, bool Waited)> _RunWhileLockedAsync<T>(
        string lockSql,
        Guid id,
        Func<Task<T>> operation,
        CancellationToken ct
    )
    {
        await using var writer = (SqlConnection)_fixture.CreateConnection();
        await using var transaction = await _LockAsync(writer, lockSql, id, ct);

        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = operation();
        var blocked = _WaitUntilBlockedByAsync(writer.ServerProcessId, watch.Token);
        var waited = await Task.WhenAny(running, blocked) == blocked;

        await watch.CancelAsync();
        await transaction.RollbackAsync(ct);

        return (await running, waited);
    }

    // The lock lasts until the transaction or the connection ends.
    private static async Task<SqlTransaction> _LockAsync(
        SqlConnection writer,
        string lockSql,
        Guid id,
        CancellationToken ct
    )
    {
        await writer.OpenAsync(ct);
        var transaction = (SqlTransaction)await writer.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await using var command = writer.CreateCommand();
        command.Transaction = transaction;
#pragma warning disable CA2100 // Test SQL built from fixture-qualified table names with a parameterized id.
        command.CommandText = $"{lockSql} SELECT @@ROWCOUNT;";
#pragma warning restore CA2100
        command.Parameters.AddWithValue("@id", id);
        (await command.ExecuteScalarAsync(ct)).Should().Be(1, "the transaction must hold exactly the row under test");

        return transaction;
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

    // Records the isolation level of each connection the store opens after Start.
    private sealed class _SessionIsolationInterceptor : DbConnectionInterceptor
    {
        private readonly ConcurrentQueue<IsolationLevel> _levels = new();
        private volatile bool _started;

        public IReadOnlyCollection<IsolationLevel> Levels => _levels;

        public void Start() => _started = true;

        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default
        )
        {
            if (!_started)
            {
                return;
            }

            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT transaction_isolation_level FROM sys.dm_exec_sessions WHERE session_id = @@SPID;";
            _levels.Enqueue(
                Convert.ToInt32(
                    await command.ExecuteScalarAsync(cancellationToken),
                    CultureInfo.InvariantCulture
                ) switch
                {
                    2 => IsolationLevel.ReadCommitted,
                    4 => IsolationLevel.Serializable,
                    var other => throw new InvalidOperationException($"Unexpected session isolation level {other}."),
                }
            );
        }
    }
}
