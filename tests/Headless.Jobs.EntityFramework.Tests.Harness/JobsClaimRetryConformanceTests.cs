// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Transactions;
using Headless.Fencing;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// Native claim scopes retry a transient fault raised before their commit as a whole, in a fresh transaction, on every
/// engine, and never retry a fault raised by the commit. Each provider supplies the exception its driver raises for a
/// deadlock victim.
/// </summary>
public abstract class JobsClaimRetryConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _ClaimRetryEventName = "JobsClaimTransientRetry";

    protected TFixture Fixture => fixture;

    /// <summary>Creates the exception the provider's driver raises when the database picks a deadlock victim.</summary>
    protected abstract Exception CreateTransientClaimFailure();

    /// <summary>Returns whether <paramref name="exception" /> is the failure <see cref="CreateTransientClaimFailure" /> made.</summary>
    protected abstract bool IsInjectedFailure(Exception exception);

    [Fact]
    public virtual Task transient_fault_before_commit_is_retried_and_commits_correct_durable_state() =>
        _WithArmedRetryScenarioAsync(
            "deadlock-retry-a",
            "deadlock-retry",
            ClaimFaultPoint.Begin,
            failuresToInject: 1,
            async (persistence, jobId, fault, logs, ct) =>
            {
                var claimed = await persistence.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);

                // The retry path really ran: the first scope failed, the second committed.
                fault.InjectedFailureCount.Should().Be(1);
                fault.AttemptCount.Should().Be(2);
                _CountClaimRetries(logs).Should().Be(1);
                claimed.Should().ContainSingle().Which.Id.Should().Be(jobId);
                claimed[0].Lease.Holder.Should().NotBeNullOrWhiteSpace();
                var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(jobId, ct);
                status.Should().Be((int)JobStatus.Queued);
                JobsCoordinationFixtureExtensions.ActiveHolder(lease).Should().Be(claimed[0].Lease.Holder);
                lease.ExpiresAt.Should().NotBeNull();
            },
            AbortToken
        );

    [Fact]
    public virtual Task transient_retries_are_bounded_and_the_driver_exception_propagates() =>
        // One initial attempt plus the strategy's two retries — the budget is bounded, not infinite.
        _AssertFailedClaimRolledBackAsync(
            "deadlock-retry-b",
            "deadlock-exhausted",
            ClaimFaultPoint.Begin,
            expectedFailures: 3,
            expectedRetries: 2,
            AbortToken
        );

    [Fact]
    public virtual Task transient_fault_from_the_commit_is_not_retried_and_the_driver_exception_propagates() =>
        // A commit fault may come from a claim the database already made durable, so it is never retried, even
        // when the driver calls it transient.
        _AssertFailedClaimRolledBackAsync(
            "commit-fault",
            "commit-fault",
            ClaimFaultPoint.Commit,
            expectedFailures: 1,
            expectedRetries: 0,
            AbortToken
        );

    [Fact]
    public virtual async Task reading_a_job_by_id_retries_a_deadlock()
    {
        var ct = AbortToken;
        var fault = new _FirstReadFaultInterceptor(CreateTransientClaimFailure);
        await using var host = await fixture.StartHostAsync(
            "read-deadlock-retry",
            start: false,
            interceptor: fault,
            cancellationToken: ct
        );
        var job = new TimeJobEntity { Id = Guid.NewGuid(), Function = "read-deadlock-retry" };
        await host.Persistence.AddTimeJobsAsync([job], ct);
        fault.Arm();

        var read = await host.Persistence.GetTimeJobByIdAsync(job.Id, ct);

        fault.HasFired.Should().BeTrue();
        read.Should().NotBeNull();
        read!.Id.Should().Be(job.Id);
    }

    [Fact]
    public virtual async Task reading_join_branches_retries_a_deadlock()
    {
        var ct = AbortToken;
        var fault = new _CountingReadFaultInterceptor(
            command => command.CommandText.Contains("join", StringComparison.OrdinalIgnoreCase),
            failuresToInject: 1,
            CreateTransientClaimFailure
        );
        await using var host = await fixture.StartHostAsync(
            "join-branches-deadlock-retry",
            start: false,
            interceptor: fault,
            cancellationToken: ct
        );
        var joinId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        await fixture.SeedTimeJobAsync(branchId, "branch-fn", (int)JobStatus.Succeeded, ownerId: null, ct);
        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET \"JoinId\" = @joinId WHERE \"Id\" = @id;",
            ct,
            ("@joinId", joinId),
            ("@id", branchId)
        );
        fault.Arm();

        var branches = await host.Persistence.GetJoinBranchesAsync(joinId, ct);

        fault.AttemptCount.Should().Be(2);
        fault.InjectedFailureCount.Should().Be(1);
        branches.Should().ContainSingle().Which.Id.Should().Be(branchId);
    }

    [Fact]
    public virtual async Task reading_inside_a_callers_transaction_scope_retries_a_deadlock()
    {
        var ct = AbortToken;
        var fault = new _CountingReadFaultInterceptor(
            command => command.CommandText.Contains("join", StringComparison.OrdinalIgnoreCase),
            failuresToInject: 1,
            CreateTransientClaimFailure
        );
        await using var host = await fixture.StartHostAsync(
            "read-caller-scope-retry",
            start: false,
            interceptor: fault,
            cancellationToken: ct
        );
        var joinId = Guid.NewGuid();
        fault.Arm();

        using var scope = new TransactionScope(
            TransactionScopeOption.Required,
            TransactionScopeAsyncFlowOption.Enabled
        );

        var branches = await host.Persistence.GetJoinBranchesAsync(joinId, ct);

        branches.Should().BeEmpty();
        fault.AttemptCount.Should().Be(2, "the read never joins the caller's scope, so its deadlock is safe to retry");
        fault.InjectedFailureCount.Should().Be(1);
    }

    [Fact]
    public virtual async Task reading_does_not_multiply_retries_beyond_configured_limit()
    {
        var ct = AbortToken;
        var fault = new _CountingReadFaultInterceptor(
            command => command.CommandText.Contains("join", StringComparison.OrdinalIgnoreCase),
            failuresToInject: int.MaxValue,
            CreateTransientClaimFailure
        );
        await using var host = await fixture.StartHostAsync(
            "read-retry-bounded",
            start: false,
            interceptor: fault,
            cancellationToken: ct
        );
        var isRetryingStrategy = await _UsesRetryingExecutionStrategyAsync(host.Services, ct);
        var joinId = Guid.NewGuid();
        fault.Arm();

        var act = () => host.Persistence.GetJoinBranchesAsync(joinId, ct);
        var ex = (await act.Should().ThrowAsync<Exception>()).Which;

        if (isRetryingStrategy)
        {
            // EnableRetryOnFailure(1) executes 1 initial attempt + 1 retry; the store must not multiply that by 5.
            ex.Should().BeOfType<RetryLimitExceededException>();
            fault.AttemptCount.Should().Be(2);
        }
        else
        {
            _ContainsInjectedFailure(ex).Should().BeTrue();
            fault.AttemptCount.Should().Be(5);
        }
    }

    private static async Task<bool> _UsesRetryingExecutionStrategyAsync(
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var factory = services.GetRequiredService<IDbContextFactory<JobsDbContext>>();
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        return context.Database.CreateExecutionStrategy().RetriesOnFailure;
    }

    private bool _ContainsInjectedFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (IsInjectedFailure(current))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A claim is durable before it loads the rows it took. A deadlock on that load must not lose the claim: the rows
    /// would stay leased to a node that never runs them.
    /// </summary>
    [Fact]
    public virtual Task loading_the_jobs_a_fallback_claim_took_retries_a_deadlock() =>
        _AssertClaimSurvivesLoadDeadlockAsync(
            "fallback-load-deadlock",
            SeedTimeJobAsync,
            async (store, _, ct) => (await store.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct)).Select(x => x.Id),
            AbortToken
        );

    [Fact]
    public virtual Task loading_immediately_acquired_jobs_retries_a_deadlock() =>
        _AssertClaimSurvivesLoadDeadlockAsync(
            "immediate-load-deadlock",
            SeedTimeJobAsync,
            async (store, id, ct) => (await store.AcquireImmediateTimeJobsAsync([id], ct)).Select(x => x.Id),
            AbortToken
        );

    [Fact]
    public virtual Task loading_the_occurrences_a_fallback_claim_took_retries_a_deadlock() =>
        _AssertClaimSurvivesLoadDeadlockAsync(
            "fallback-cron-load-deadlock",
            SeedOccurrenceAsync,
            async (store, _, ct) =>
                (await store.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct)).Select(x => x.Id),
            AbortToken
        );

    [Fact]
    public virtual Task loading_immediately_acquired_occurrences_retries_a_deadlock() =>
        _AssertClaimSurvivesLoadDeadlockAsync(
            "immediate-cron-load-deadlock",
            SeedOccurrenceAsync,
            async (store, id, ct) => (await store.AcquireImmediateCronOccurrencesAsync([id], ct)).Select(x => x.Id),
            AbortToken
        );

    /// <summary>
    /// A dashboard request that ends while its run-now occurrence is claimed still gets the occurrence, so the dispatcher
    /// can hand it back.
    /// </summary>
    [Fact]
    public virtual Task loading_immediately_acquired_occurrences_outlives_the_callers_cancellation() =>
        _AssertClaimSurvivesLoadDeadlockAsync(
            "immediate-cron-load-cancelled",
            SeedOccurrenceAsync,
            async (store, id, ct) => (await store.AcquireImmediateCronOccurrencesAsync([id], ct)).Select(x => x.Id),
            AbortToken,
            callerStopsWaiting: true
        );

    /// <summary>
    /// A caller that stops waiting once the claim is durable still gets the rows, because only the caller can hand them
    /// back; otherwise they would stay leased to a node that never runs them.
    /// </summary>
    [Fact]
    public virtual Task loading_immediately_acquired_jobs_outlives_the_callers_cancellation() =>
        _AssertClaimSurvivesLoadDeadlockAsync(
            "immediate-load-cancelled",
            SeedTimeJobAsync,
            async (store, id, ct) => (await store.AcquireImmediateTimeJobsAsync([id], ct)).Select(x => x.Id),
            AbortToken,
            callerStopsWaiting: true
        );

    [Fact]
    public virtual async Task loading_what_a_claim_took_leaves_no_connection_open_on_a_pooled_context()
    {
        // given
        var ct = AbortToken;
        await using var host = await fixture.StartHostAsync(
            "claim-connection",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            useNativeClaims: true,
            cancellationToken: ct
        );
        var store = host.Persistence;

        // when
        var fallbackJob = await SeedTimeJobAsync(store, ct);
        var fallbackJobs = await store.QueueTimedOutTimeJobsAsync(ct).ToArrayAsync(ct);
        var immediateJob = await SeedTimeJobAsync(store, ct);
        var immediateJobs = await store.AcquireImmediateTimeJobsAsync([immediateJob], ct);
        var fallbackOccurrence = await SeedOccurrenceAsync(store, ct);
        var fallbackOccurrences = await store.QueueTimedOutCronJobOccurrencesAsync(ct).ToArrayAsync(ct);
        var immediateOccurrence = await SeedOccurrenceAsync(store, ct);
        var immediateOccurrences = await store.AcquireImmediateCronOccurrencesAsync([immediateOccurrence], ct);

        // then
        fallbackJobs.Select(x => x.Id).Should().Equal(fallbackJob);
        immediateJobs.Select(x => x.Id).Should().Equal(immediateJob);
        fallbackOccurrences.Select(x => x.Id).Should().Equal(fallbackOccurrence);
        immediateOccurrences.Select(x => x.Id).Should().Equal(immediateOccurrence);
        await JobsPooledContexts.ShouldHoldNoConnectionAsync(host.Services, ct);
    }

    /// <summary>
    /// The scheduler sleeps on this read. A deadlock on either of its statements must cost it a retry, not the poll: a
    /// failed poll is repeated only after a second.
    /// </summary>
    [Theory]
    [InlineData(false)] // the earliest due time
    [InlineData(true)] // the rows due then
    public virtual async Task peeking_the_next_due_jobs_retries_a_deadlock(bool loadsDueRows)
    {
        var ct = AbortToken;
        var fault = new _CountingReadFaultInterceptor(
            command =>
                loadsDueRows
                    ? JobsReadCommands.LoadsJobs(command)
                    : command.CommandText.Contains("StoreNow", StringComparison.OrdinalIgnoreCase),
            failuresToInject: 1,
            CreateTransientClaimFailure
        );
        await using var host = await fixture.StartHostAsync(
            "peek-deadlock",
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            interceptor: fault,
            cancellationToken: ct
        );
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "peek-deadlock",
            ScheduledAt = _FarFuture,
        };
        await host.Persistence.AddTimeJobsAsync([job], ct);
        fault.Arm();

        var peek = await host.Persistence.GetEarliestTimeJobsAsync(ct);

        fault.InjectedFailureCount.Should().Be(1);
        peek.Jobs.Select(x => x.Id).Should().Equal(job.Id);
    }

    /// <summary>
    /// A scheduler poll that fails gives back only what it claimed itself. A row this node holds for another path, here
    /// an immediate claim whose job still waits for a worker, must keep its claim, or only the fallback sweep runs it.
    /// </summary>
    [Fact]
    public virtual async Task a_failed_poll_leaves_the_claims_of_other_paths_alone()
    {
        var ct = AbortToken;
        // The restart below can cancel the first poll that fails, so a second one makes sure that a poll fails by itself.
        const int failures = 2;
        var fault = new _CountingReadFaultInterceptor(
            command =>
                command.CommandText.Contains("StoreNow", StringComparison.Ordinal)
                && command.CommandText.Contains(fixture.QualifiedTimeJobsTable, StringComparison.Ordinal),
            failures,
            // Not a transient fault, so neither the store nor a retrying execution strategy repeats the read.
            () => new InvalidOperationException("The injected poll failure.")
        );
        await using var host = await fixture.StartHostAsync(
            "failed-poll-claims",
            interceptor: fault,
            runBackgroundServices: true,
            cancellationToken: ct
        );
        var id = await SeedTimeJobAsync(host.Persistence, ct);
        var claimed = (
            await ((IJobImmediateAdmission<CronJobEntity>)host.Persistence).QueueImmediateTimeJobsAsync([id], ct)
        )
            .Should()
            .ContainSingle()
            .Subject;
        fault.Arm();

        host.Services.GetRequiredService<IJobsHostScheduler>().Restart();
        // The poll after the failed ones starts only once their cleanup is over.
        await Eventually.UntilAsync(
            _ => Task.FromResult(fault.AttemptCount > failures),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(50),
            cancellationToken: ct,
            conditionExpression: "the scheduler polls again after its failed polls"
        );

        var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(id, ct);
        status.Should().Be((int)JobStatus.Queued);
        lease.State.Should().Be(RowLeaseState.Active);
        lease.Generation.Should().Be(claimed.Lease.Generation);
    }

    // A fixed past time is due on any database clock.
    private static readonly DateTimeOffset _PastDue = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // The peek returns the earliest row however far away it is, so a fixed future time needs no database clock.
    private static readonly DateTimeOffset _FarFuture = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    protected static async Task<Guid> SeedTimeJobAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken ct
    )
    {
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "load-deadlock",
            ScheduledAt = _PastDue,
        };
        await store.AddTimeJobsAsync([job], ct);

        return job.Id;
    }

    protected static async Task<Guid> SeedOccurrenceAsync(
        IJobPersistenceProvider<TimeJobEntity, CronJobEntity> store,
        CancellationToken ct
    )
    {
        var definition = new CronJobEntity
        {
            Id = Guid.NewGuid(),
            Function = "load-deadlock",
            Expression = "* * * * *",
        };
        await store.InsertCronJobsAsync([definition], ct);
        var occurrence = new CronJobOccurrenceEntity<CronJobEntity>
        {
            Id = Guid.NewGuid(),
            CronJobId = definition.Id,
            ScheduledAt = _PastDue,
        };
        await store.InsertCronJobOccurrencesAsync([occurrence], ct);

        return occurrence.Id;
    }

    private async Task _AssertClaimSurvivesLoadDeadlockAsync(
        string nodeId,
        Func<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>, CancellationToken, Task<Guid>> seed,
        Func<
            IJobPersistenceProvider<TimeJobEntity, CronJobEntity>,
            Guid,
            CancellationToken,
            Task<IEnumerable<Guid>>
        > claim,
        CancellationToken ct,
        bool callerStopsWaiting = false
    )
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var fault = new _FirstReadFaultInterceptor(() =>
        {
            if (callerStopsWaiting)
            {
                caller.Cancel();
            }

            return CreateTransientClaimFailure();
        });
        await using var host = await fixture.StartHostAsync(
            nodeId,
            waitForStampOwner: true,
            stopBackgroundRecovery: true,
            useNativeClaims: true,
            interceptor: fault,
            cancellationToken: ct
        );
        var id = await seed(host.Persistence, ct);
        fault.Arm();

        var claimed = await claim(host.Persistence, id, caller.Token);

        fault.HasFired.Should().BeTrue();
        claimed.Should().Equal(id);
    }

    /// <summary>Fails the first load after <see cref="Arm" />; the reads that pick or grant a claim pass through.</summary>
    private sealed class _FirstReadFaultInterceptor(Func<Exception> createFailure) : DbCommandInterceptor
    {
        private const int _Armed = 1;
        private const int _Fired = 2;
        private int _state;

        public bool HasFired => Volatile.Read(ref _state) == _Fired;

        public void Arm() => Volatile.Write(ref _state, _Armed);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            return
                JobsReadCommands.LoadsJobs(command) && Interlocked.CompareExchange(ref _state, _Fired, _Armed) == _Armed
                ? throw createFailure()
                : base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class _CountingReadFaultInterceptor(
        Func<DbCommand, bool> matches,
        int failuresToInject,
        Func<Exception> createFailure
    ) : DbCommandInterceptor
    {
        private int _armed;
        private int _attempts;
        private int _injectedFailures;

        public int AttemptCount => Volatile.Read(ref _attempts);

        public int InjectedFailureCount => Volatile.Read(ref _injectedFailures);

        public void Arm() => Volatile.Write(ref _armed, 1);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            if (Volatile.Read(ref _armed) == 1 && matches(command))
            {
                if (Interlocked.Increment(ref _attempts) <= failuresToInject)
                {
                    Interlocked.Increment(ref _injectedFailures);
                    throw createFailure();
                }
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private Task _AssertFailedClaimRolledBackAsync(
        string nodeId,
        string function,
        ClaimFaultPoint point,
        int expectedFailures,
        int expectedRetries,
        CancellationToken ct
    ) =>
        _WithArmedRetryScenarioAsync(
            nodeId,
            function,
            point,
            failuresToInject: int.MaxValue,
            async (persistence, jobId, fault, logs, innerCt) =>
            {
                var claim = async () => await persistence.QueueTimedOutTimeJobsAsync(innerCt).ToArrayAsync(innerCt);

                IsInjectedFailure((await claim.Should().ThrowAsync<Exception>()).Which).Should().BeTrue();
                fault.InjectedFailureCount.Should().Be(expectedFailures);
                _CountClaimRetries(logs).Should().Be(expectedRetries);
                // The claim rolled back, so the row was never leased.
                var (status, lease, _, _) = await fixture.ReadTimeJobDetailAsync(jobId, innerCt);
                status.Should().Be((int)JobStatus.Idle);
                lease.Should().Be(default(RowLeaseSnapshot));
            },
            ct
        );

    private async Task _WithArmedRetryScenarioAsync(
        string nodeId,
        string function,
        ClaimFaultPoint point,
        int failuresToInject,
        Func<
            IJobPersistenceProvider<TimeJobEntity, CronJobEntity>,
            Guid,
            ClaimFaultInterceptor,
            RecordingLoggerProvider,
            CancellationToken,
            Task
        > verify,
        CancellationToken ct
    )
    {
        var fault = new ClaimFaultInterceptor(point, failuresToInject, CreateTransientClaimFailure);
        using var logs = new RecordingLoggerProvider();
        // The claim yields nothing, and never opens the transaction the fault fails, until the node holds a
        // stamp owner, which waitForStampOwner guarantees before Arm().
        await using var host = await fixture.StartHostAsync(
            nodeId,
            waitForStampOwner: true,
            useNativeClaims: true,
            interceptor: fault,
            configureServices: services => services.AddLogging(logging => logging.AddProvider(logs)),
            cancellationToken: ct
        );
        var job = new TimeJobEntity
        {
            Id = Guid.NewGuid(),
            Function = function,
            ScheduledAt = FixedInstants.LongPast,
        };
        await host.Persistence.AddTimeJobsAsync([job], ct);
        fault.Arm();

        await verify(host.Persistence, job.Id, fault, logs, ct);
    }

    private static int _CountClaimRetries(RecordingLoggerProvider logs) =>
        logs.Entries.Count(entry => string.Equals(entry.EventId.Name, _ClaimRetryEventName, StringComparison.Ordinal));
}

/// <summary>Where <see cref="ClaimFaultInterceptor" /> fails the claim scope.</summary>
public enum ClaimFaultPoint
{
    /// <summary>The claim transaction's begin: before the commit, so the scope is retried.</summary>
    Begin = 0,

    /// <summary>The claim transaction's commit: the scope is never retried.</summary>
    Commit = 1,
}

/// <summary>
/// Fails the claim scope with the provider's own transient exception, at the EF transaction begin or commit rather
/// than in a <c>DbCommandInterceptor</c>, because the native claim statements are raw ADO commands built off the
/// underlying connection and never reach EF's command interception pipeline. The begin and the commit are the first
/// and last EF-observable steps inside the retried scope, so a failure at the begin discards the attempt the way a
/// fault in its statements does.
/// </summary>
public sealed class ClaimFaultInterceptor(ClaimFaultPoint point, int failuresToInject, Func<Exception> createFailure)
    : DbCommandInterceptor,
        IDbTransactionInterceptor
{
    // Transactions that carried an EF-issued command. The native claim scope issues none — it builds raw ADO
    // commands off the underlying connection — so this is what separates a claim commit from an unrelated EF
    // write (the dead-owner reclaimer's ExecuteUpdate, seeding, coordination bookkeeping) sharing the host. Npgsql
    // reuses one transaction object per pooled connection, so the mark is cleared whenever a transaction starts.
    private readonly ConcurrentDictionary<DbTransaction, byte> _efTouchedTransactions = new();
    private int _armed;
    private int _attempts;
    private int _injectedFailures;

    /// <summary>
    /// Claim-scope begins or commits (per <see cref="ClaimFaultPoint" />) observed after <see cref="Arm" />,
    /// including the ones that were failed.
    /// </summary>
    public int AttemptCount => Volatile.Read(ref _attempts);

    /// <summary>Injected failures actually thrown — proves the retry path was exercised, not skipped.</summary>
    public int InjectedFailureCount => Volatile.Read(ref _injectedFailures);

    /// <summary>Starts faulting; called after seeding so setup writes commit normally.</summary>
    public void Arm() => Interlocked.Exchange(ref _armed, 1);

    public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default
    )
    {
        // Only the claim scope begins an EF transaction once the test arms the interceptor: the other EF work the
        // host runs is single-statement and implicit-transaction.
        if (point == ClaimFaultPoint.Begin)
        {
            _InjectIfArmed();
        }

        return ValueTask.FromResult(result);
    }

    public DbTransaction TransactionStarted(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result
    )
    {
        _efTouchedTransactions.TryRemove(result, out _);

        return result;
    }

    public ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection,
        TransactionEndEventData eventData,
        DbTransaction result,
        CancellationToken cancellationToken = default
    )
    {
        _efTouchedTransactions.TryRemove(result, out _);

        return ValueTask.FromResult(result);
    }

    public ValueTask<InterceptionResult> TransactionCommittingAsync(
        DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    )
    {
        if (point == ClaimFaultPoint.Commit && !_efTouchedTransactions.ContainsKey(transaction))
        {
            _InjectIfArmed();
        }

        return ValueTask.FromResult(result);
    }

    private void _InjectIfArmed()
    {
        if (Volatile.Read(ref _armed) == 1 && Interlocked.Increment(ref _attempts) <= failuresToInject)
        {
            Interlocked.Increment(ref _injectedFailures);

            throw createFailure();
        }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result
    )
    {
        _TrackTransaction(command);

        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default
    )
    {
        _TrackTransaction(command);

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result
    )
    {
        _TrackTransaction(command);

        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        _TrackTransaction(command);

        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result
    )
    {
        _TrackTransaction(command);

        return base.ScalarExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default
    )
    {
        _TrackTransaction(command);

        return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void _TrackTransaction(DbCommand command)
    {
        if (command.Transaction is { } transaction)
        {
            _efTouchedTransactions.TryAdd(transaction, 0);
        }
    }
}
