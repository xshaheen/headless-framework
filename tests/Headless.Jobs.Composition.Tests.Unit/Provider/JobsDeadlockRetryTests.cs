// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Reflection;
using System.Transactions;
using Headless;
using Headless.Coordination;
using Headless.Fencing;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.Infrastructure;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.Sqlite;
using Headless.Sql.SqlServer;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests.Provider;

public sealed class JobsDeadlockRetryTests : TestBase
{
    private static readonly DateTimeOffset _Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    // The store's wait between the first deadlock and the first retry.
    private static readonly TimeSpan _FirstBackOff = TimeSpan.FromMilliseconds(10);

    [Fact]
    public async Task should_retry_deadlock_on_time_job_renewal_and_report_lost_when_owner_drops_between_attempts()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var owner = harness.Owner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner.DisplayOwner, AbortToken);

        var attempts = 0;
        harness.OnConnectionOpening = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                // Ownership drops before the retry attempt runs.
                owner.IsLive = false;
                throw new _FakeDeadlockException();
            }
        };

        var result = await harness
            .Store.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(jobId, 1),
                owner.DisplayOwner,
                slideDescendants: false,
                AbortToken
            )
            .Bounded();

        attempts.Should().Be(1);
        result.Should().Be(JobLeaseRenewalResult.Lost);
    }

    [Fact]
    public async Task should_retry_deadlock_on_cron_occurrence_renewal_and_extend_lease()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var owner = harness.Owner.DisplayOwner;
        var cronId = Guid.NewGuid();
        var occurrenceId = Guid.NewGuid();
        await harness.SeedRunningCronOccurrenceAsync(cronId, occurrenceId, owner, AbortToken);

        var attempts = 0;
        harness.OnConnectionOpening = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };

        var result = await harness
            .Store.RenewCronJobOccurrenceLeaseAsync(JobsLeaseTables.CronOccurrence(occurrenceId, 1), owner, AbortToken)
            .Bounded();

        attempts.Should().Be(2);
        result.Should().Be(JobLeaseRenewalResult.Active);
    }

    [Fact]
    public async Task should_retry_time_job_renewal_inside_a_callers_transaction_scope()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var owner = harness.Owner.DisplayOwner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);

        var attempts = 0;
        var openedInTheScope = false;
        harness.OnConnectionOpening = () =>
        {
            openedInTheScope |= Transaction.Current is not null;

            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };

        using var scope = new TransactionScope(
            TransactionScopeOption.Required,
            TransactionScopeAsyncFlowOption.Enabled
        );

        var result = await harness
            .Store.RenewTimeJobLeaseAsync(JobsLeaseTables.TimeJob(jobId, 1), owner, slideDescendants: false, AbortToken)
            .Bounded();

        attempts
            .Should()
            .Be(2, "the renewal never joins the caller's scope, so its deadlock ended nothing of the caller's");
        openedInTheScope.Should().BeFalse("a connection joins the scope that is current while it opens");
        result.Should().Be(JobLeaseRenewalResult.Active);
    }

    [Fact]
    public async Task should_not_retry_read_inside_caller_db_transaction()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var attempts = 0;
        harness.OnReaderExecuting = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new _FakeDeadlockException();
        };

        await using var callerContext = harness.CreateRawContext();
        await using var tx = await callerContext.Database.BeginTransactionAsync(AbortToken);
        harness.PinnedCallerContext = callerContext;

        var act = () => harness.Store.GetJoinBranchesAsync(Guid.NewGuid(), AbortToken);

        await act.Should().ThrowAsync<_FakeDeadlockException>();
        attempts.Should().Be(1, "a deadlock inside a caller's EF transaction must not retry on its own");
    }

    [Fact]
    public async Task should_not_retry_time_job_renewal_inside_caller_db_transaction()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var owner = harness.Owner.DisplayOwner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);

        await using var callerContext = harness.CreateRawContext();
        await using var tx = await callerContext.Database.BeginTransactionAsync(AbortToken);
        var attempts = 0;
        // Inject a SQLite trigger failure on UPDATE while the caller's transaction is open; the dialect classifies
        // SQLITE_ABORT (4) from RAISE(ABORT, 'simulated_deadlock') as SqlErrorKind.Deadlock.
        await callerContext.Database.ExecuteSqlRawAsync(
            """
            CREATE TEMP TRIGGER trg_sim_deadlock
            BEFORE UPDATE ON TimeJobs
            BEGIN
                SELECT RAISE(ABORT, 'simulated_deadlock');
            END;
            """,
            AbortToken
        );
        harness.OnDeadlockClassified = () => Interlocked.Increment(ref attempts);
        harness.PinnedCallerContext = callerContext;

        var act = () =>
            harness.Store.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(jobId, 1),
                owner,
                slideDescendants: false,
                AbortToken
            );

        await act.Should().ThrowAsync<SqliteException>();
        attempts.Should().Be(0, "inCallerTransaction short-circuits retry before classifying the deadlock");
    }

    [Fact]
    public async Task should_stop_retrying_renewal_once_renewal_interval_elapses()
    {
        var schedulerOptions = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromMilliseconds(300),
            LeaseRenewalInterval = TimeSpan.FromMilliseconds(100),
        };
        var retryClock = new TimerSignalingFakeTimeProvider(_Now);
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken, schedulerOptions, retryClock);
        var owner = harness.Owner.DisplayOwner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);

        var attempts = 0;
        harness.OnConnectionOpening = () =>
        {
            Interlocked.Increment(ref attempts);
            retryClock.Advance(schedulerOptions.LeaseRenewalInterval.Value);
            throw new _FakeDeadlockException();
        };

        var act = () =>
            harness
                .Store.RenewTimeJobLeaseAsync(
                    JobsLeaseTables.TimeJob(jobId, 1),
                    owner,
                    slideDescendants: false,
                    AbortToken
                )
                .Bounded();

        await act.Should().ThrowAsync<_FakeDeadlockException>();
        attempts.Should().Be(1, "once LeaseRenewalInterval has elapsed on attempt 0, no further retry should start");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_surface_original_deadlock_when_retry_attempt_hits_renewal_interval_deadline(
        bool throwProviderExceptionOnCancel
    )
    {
        var schedulerOptions = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromSeconds(3),
            LeaseRenewalInterval = TimeSpan.FromSeconds(1),
        };
        var retryClock = new TimerSignalingFakeTimeProvider(_Now);
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken, schedulerOptions, retryClock);
        var owner = harness.Owner.DisplayOwner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);

        var renew = () =>
            harness.Store.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(jobId, 1),
                owner,
                slideDescendants: false,
                AbortToken
            );

        var attempts = 0;
        var firstDeadlock = new _FakeDeadlockException();
        var retryWaiting = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        harness.OnConnectionOpeningAsync = async ct =>
        {
            var attempt = Interlocked.Increment(ref attempts);
            if (attempt == 1)
            {
                throw firstDeadlock;
            }

            try
            {
                retryWaiting.TrySetResult(ct);
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException) when (throwProviderExceptionOnCancel)
            {
                // Simulates drivers (e.g., SqlClient) that wrap statement cancellation in a provider DbException.
                throw new _FakeCancelledCommandException();
            }
        };

        var renewal = renew();
        await retryClock.WaitForTimerAsync(_FirstBackOff, AbortToken);
        retryClock.Advance(_FirstBackOff);
        var retryToken = await retryWaiting.Task.Bounded();

        var lastInstant = TimeSpan.FromMilliseconds(1);
        retryClock.Advance(TimeSpan.FromSeconds(1) - _FirstBackOff - lastInstant);
        retryToken.IsCancellationRequested.Should().BeFalse("the interval has not elapsed yet");
        retryClock.Advance(lastInstant);
        retryToken.IsCancellationRequested.Should().BeTrue("the interval ends on the retry clock");

        var act = async () => await renewal.Bounded();
        var thrown = (await act.Should().ThrowAsync<_FakeDeadlockException>()).Which;
        thrown.Should().BeSameAs(firstDeadlock);
        attempts.Should().Be(2, "attempt 0 deadlocked immediately and attempt 1 was cut off by the renewal deadline");
    }

    [Fact]
    public async Task should_surface_original_deadlock_without_retrying_when_renewal_interval_elapses_during_back_off()
    {
        var schedulerOptions = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromSeconds(3),
            LeaseRenewalInterval = TimeSpan.FromSeconds(1),
        };
        var retryClock = new TimerSignalingFakeTimeProvider(_Now);
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken, schedulerOptions, retryClock);
        var owner = harness.Owner.DisplayOwner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);

        var attempts = 0;
        var firstDeadlock = new _FakeDeadlockException();
        harness.OnConnectionOpening = () =>
        {
            Interlocked.Increment(ref attempts);
            throw firstDeadlock;
        };

        var renew = () =>
            harness.Store.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(jobId, 1),
                owner,
                slideDescendants: false,
                AbortToken
            );

        var renewal = renew();
        await retryClock.WaitForTimerAsync(_FirstBackOff, AbortToken);
        retryClock.Advance(schedulerOptions.LeaseRenewalInterval.Value);

        var act = async () => await renewal.Bounded();
        var thrown = (await act.Should().ThrowAsync<_FakeDeadlockException>()).Which;
        thrown.Should().BeSameAs(firstDeadlock);
        attempts.Should().Be(1, "the back-off outlasted the renewal interval, so no time was left for a retry");
    }

    [Fact]
    public async Task should_wait_at_most_half_the_remaining_interval_before_retrying_renewal()
    {
        var schedulerOptions = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromSeconds(3),
            LeaseRenewalInterval = TimeSpan.FromSeconds(1),
        };
        var retryClock = new TimerSignalingFakeTimeProvider(_Now);
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken, schedulerOptions, retryClock);
        var owner = harness.Owner.DisplayOwner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);

        var attempts = 0;
        harness.OnConnectionOpening = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                retryClock.Advance(TimeSpan.FromMilliseconds(994));
                throw new _FakeDeadlockException();
            }
        };

        var renew = () =>
            harness.Store.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(jobId, 1),
                owner,
                slideDescendants: false,
                AbortToken
            );

        var renewal = renew();
        var backOff = await retryClock.WaitForTimerAsync(AbortToken);
        backOff.Should().Be(TimeSpan.FromMilliseconds(3), "6 ms of the interval were left");
        retryClock.Advance(backOff);

        (await renewal.Bounded()).Should().Be(JobLeaseRenewalResult.Active);
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_surface_cancellation_when_caller_cancels_during_renewal_retry()
    {
        var retryClock = new TimerSignalingFakeTimeProvider(_Now);
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken, retryClock: retryClock);
        var owner = harness.Owner.DisplayOwner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);

        var attempts = 0;
        var retryWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.OnConnectionOpeningAsync = ct =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new _FakeDeadlockException();
            }

            retryWaiting.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        };

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var renew = () =>
            harness.Store.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(jobId, 1),
                owner,
                slideDescendants: false,
                caller.Token
            );

        var renewal = renew();
        await retryClock.WaitForTimerAsync(_FirstBackOff, AbortToken);
        retryClock.Advance(_FirstBackOff);
        await retryWaiting.Task.Bounded();
        await caller.CancelAsync();

        var act = async () => await renewal.Bounded();
        await act.Should().ThrowAsync<OperationCanceledException>();
        attempts.Should().Be(2);
    }

    [Fact]
    public async Task should_back_off_on_real_time_when_registered_app_clock_is_frozen()
    {
        var attempts = 0;
        var interceptor = new _FaultingInterceptor
        {
            OnConnectionOpening = () =>
            {
                Interlocked.Increment(ref attempts);
                throw new _FakeDeadlockException();
            },
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddSingleton(Substitute.For<INodeMembership>());
        services.AddHeadlessJobs(jobs =>
            jobs.DisableBackgroundServices()
                .UseEntityFramework(ef =>
                    ef.UsePortableClaims(new _DeadlockDialect(SqliteDialect.Instance))
                        .UseJobsDbContext<JobsDbContext>(db =>
                            db.UseSqlite("Data Source=:memory:").AddInterceptors(interceptor)
                        )
                )
        );
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IJobPersistenceProvider<TimeJobEntity, CronJobEntity>>();

        var act = () => store.GetJoinBranchesAsync(Guid.NewGuid(), AbortToken).Bounded();

        await act.Should().ThrowAsync<_FakeDeadlockException>();
        attempts.Should().Be(5, "each back-off elapses although the registered clock never advances");
    }

    [Fact]
    public async Task should_bound_renewal_retries_on_real_time_by_default_when_app_clock_is_frozen()
    {
        var schedulerOptions = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromMilliseconds(300),
            LeaseRenewalInterval = TimeSpan.FromMilliseconds(100),
        };
        // The harness gives the store an app clock that never advances, and no retry clock.
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken, schedulerOptions);
        var owner = harness.Owner.DisplayOwner;
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);

        var renew = () =>
            harness
                .Store.RenewTimeJobLeaseAsync(
                    JobsLeaseTables.TimeJob(jobId, 1),
                    owner,
                    slideDescendants: false,
                    AbortToken
                )
                .Bounded();

        // Compiles the renewal's query first, so the interval below is normally spent on the retry.
        (await renew()).Should().Be(JobLeaseRenewalResult.Active);

        var attempts = 0;
        var firstDeadlock = new _FakeDeadlockException();
        harness.OnConnectionOpeningAsync = ct =>
            Interlocked.Increment(ref attempts) == 1 ? throw firstDeadlock : Task.Delay(Timeout.Infinite, ct);

        // A slow machine may spend the interval before the retry starts. Both paths end in the same exception, so this
        // test asserts no attempt count.
        var thrown = (await renew.Should().ThrowAsync<_FakeDeadlockException>()).Which;
        thrown.Should().BeSameAs(firstDeadlock);
    }

    [Fact]
    public async Task should_not_retry_read_after_execution_strategy_exhausts_its_retry_limit()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var attempts = 0;
        harness.OnReaderExecuting = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new RetryLimitExceededException("strategy exhausted", new _FakeDeadlockException());
        };

        var act = () => harness.Store.GetJoinBranchesAsync(Guid.NewGuid(), AbortToken);

        await act.Should().ThrowAsync<RetryLimitExceededException>();
        attempts.Should().Be(1, "the store must not multiply retries after EF's execution strategy already exhausted");
    }

    [Theory]
    [InlineData("requeue time job")]
    [InlineData("requeue cron occurrence")]
    [InlineData("pause definition")]
    [InlineData("resume definition")]
    [InlineData("edit definition")]
    [InlineData("delete definition")]
    [InlineData("delete idle definition")]
    [InlineData("delete occurrence")]
    [InlineData("delete unchanged occurrence")]
    public async Task should_retry_operator_write_that_loses_a_deadlock(string write)
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var (jobId, cronId, occurrenceId) = await harness.SeedFailedRunsAsync(
            isPaused: string.Equals(write, "resume definition", StringComparison.Ordinal),
            AbortToken
        );
        var attempts = 0;
        harness.OnNonQueryExecuting = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };

        var applied = await _RunOperatorWriteAsync(harness, write, jobId, cronId, occurrenceId).Bounded();

        applied.Should().BeTrue();
        attempts.Should().BeGreaterThan(1, "the write runs again after the deadlock");
    }

    [Theory]
    [InlineData("stalled time jobs")]
    [InlineData("stalled occurrences")]
    [InlineData("dead node time jobs")]
    [InlineData("dead node occurrences")]
    public async Task should_retry_reclaim_pass_that_loses_a_deadlock(string pass)
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var owner = harness.Owner.DisplayOwner;
        var (jobId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid());
        await harness.SeedRunningTimeJobAsync(jobId, owner, AbortToken);
        await harness.SeedRunningCronOccurrenceAsync(Guid.NewGuid(), occurrenceId, owner, AbortToken);
        await harness.ExpireLeasesAsync(AbortToken);
        var attempts = 0;
        harness.OnNonQueryExecuting = () =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };

        var counts = await (
            pass switch
            {
                "stalled time jobs" => harness.Store.ReclaimStalledTimeJobsAsync(AbortToken),
                "stalled occurrences" => harness.Store.ReclaimStalledCronJobOccurrencesAsync(AbortToken),
                "dead node time jobs" => harness.Store.ReleaseDeadNodeTimeJobResourcesAsync(owner, AbortToken),
                "dead node occurrences" => harness.Store.ReleaseDeadNodeOccurrenceResourcesAsync(owner, AbortToken),
                _ => throw new ArgumentOutOfRangeException(nameof(pass), pass, "Unknown reclaim pass."),
            }
        ).Bounded();

        counts.Released.Should().Be(1);
        attempts.Should().BeGreaterThan(1, "the whole pass runs again after the deadlock");
    }

    // The number is the statement that loses, so the reads after a committed release are covered as well.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    [InlineData(true, 3)]
    [InlineData(false, 3)]
    [InlineData(false, 4)]
    public async Task should_retry_join_release_when_a_statement_loses_a_deadlock(bool isDue, int statement)
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var join = await harness.SeedReadyJoinAsync(
            isDue ? FixedInstants.LongPast : FixedInstants.FarFuture,
            AbortToken
        );
        var sent = 0;
        harness.OnReaderExecuting = harness.OnNonQueryExecuting = () =>
        {
            if (Interlocked.Increment(ref sent) == statement)
            {
                throw new _FakeDeadlockException();
            }
        };

        var dueAt = await harness.Store.ReleaseCompletedJoinAsync(join.ParentId!.Value, AbortToken).Bounded();

        sent.Should().BeGreaterThan(statement, "the release runs again after the deadlock");
        dueAt.Should().BeAfter(FixedInstants.LongPast);
        var stored = await harness.ReadTimeJobAsync(join.Id, AbortToken);
        stored.ScheduledAt.Should().Be(dueAt);
        stored.EligibleAt.Should().Be(isDue ? _Now : FixedInstants.FarFuture);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task should_retry_workflow_completion_release_when_a_statement_loses_a_deadlock(int statement)
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var completion = await harness.SeedReadyCompletionAsync(AbortToken);
        var sent = 0;
        harness.OnReaderExecuting = harness.OnNonQueryExecuting = () =>
        {
            if (Interlocked.Increment(ref sent) == statement)
            {
                throw new _FakeDeadlockException();
            }
        };

        var dueAt = await harness
            .Store.ReleaseWorkflowCompletionAsync(completion.WorkflowId!.Value, AbortToken)
            .Bounded();

        sent.Should().BeGreaterThan(statement, "the release runs again after the deadlock");
        dueAt.Should().Be(_Now, "a release brings a ready completion forward to the store's now");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_touch_a_row_that_another_node_claimed_between_release_attempts(bool completion)
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var waiting = completion
            ? await harness.SeedReadyCompletionAsync(AbortToken)
            : await harness.SeedReadyJoinAsync(FixedInstants.LongPast, AbortToken);
        var writes = 0;
        harness.OnNonQueryExecuting = () =>
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };
        var openings = 0;
        harness.OnConnectionOpeningAsync = ct =>
            Interlocked.Increment(ref openings) == 2
                ? harness.ExecuteSqlAsync("UPDATE TimeJobs SET Status = 'InProgress' WHERE Status = 'Idle'", ct)
                : Task.CompletedTask;

        var dueAt = await (
            completion
                ? harness.Store.ReleaseWorkflowCompletionAsync(waiting.WorkflowId!.Value, AbortToken)
                : harness.Store.ReleaseCompletedJoinAsync(waiting.ParentId!.Value, AbortToken)
        ).Bounded();

        dueAt.Should().BeNull("the claimed row needs no wake");
        (await harness.ReadTimeJobAsync(waiting.Id, AbortToken)).ScheduledAt.Should().Be(waiting.ScheduledAt);
    }

    [Fact]
    public async Task should_retry_time_job_requeue_inside_a_callers_transaction_scope()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var (jobId, _, _) = await harness.SeedFailedRunsAsync(isPaused: false, AbortToken);
        var attempts = 0;
        var openedInTheScope = false;
        harness.OnConnectionOpening = () =>
        {
            openedInTheScope |= Transaction.Current is not null;

            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };

        using var scope = new TransactionScope(
            TransactionScopeOption.Required,
            TransactionScopeAsyncFlowOption.Enabled
        );

        var outcome = await harness.Store.RequeueTimeJobAsync(jobId, traceParent: null, AbortToken).Bounded();

        attempts.Should().BeGreaterThan(1, "the requeue never joins the caller's scope, so the store runs it again");
        openedInTheScope.Should().BeFalse("a connection joins the scope that is current while it opens");
        outcome.Should().Be(JobRequeueOutcome.Requeued);
    }

    [Fact]
    public async Task should_not_retry_transaction_after_execution_strategy_exhausts_its_retry_limit()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var (_, _, occurrenceId) = await harness.SeedFailedRunsAsync(isPaused: false, AbortToken);
        var attempts = 0;
        harness.OnNonQueryExecuting = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new RetryLimitExceededException("strategy exhausted", new _FakeDeadlockException());
        };

        var act = () => harness.Store.RequeueCronJobOccurrenceAsync(occurrenceId, traceParent: null, AbortToken);

        await act.Should().ThrowAsync<RetryLimitExceededException>();
        attempts.Should().Be(1, "the store must not multiply retries after EF's execution strategy already exhausted");
    }

    [Theory]
    [InlineData("workflow dispatch grace sweep")]
    [InlineData("signal wait timeout")]
    [InlineData("time job tree delete")]
    public async Task should_not_retry_own_loop_after_execution_strategy_exhausts_its_retry_limit(string write)
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var (jobId, _, _) = await harness.SeedFailedRunsAsync(isPaused: false, AbortToken);
        var attempts = 0;
        harness.OnReaderExecuting = () =>
        {
            Interlocked.Increment(ref attempts);
            // Busy is transient to the tree delete, and the harness dialect reads the message as a deadlock.
            throw new RetryLimitExceededException("strategy exhausted", new SqliteException("simulated_deadlock", 5));
        };

        Func<Task> act = write switch
        {
            "workflow dispatch grace sweep" => async () =>
                await harness.Store.SweepExpiredWorkflowDispatchGraceAsync(TimeSpan.FromMinutes(1), 10, AbortToken),
            "signal wait timeout" => async () =>
                await harness.Store.TimeoutWorkflowWaitAsync(JobsLeaseTables.TimeJob(jobId, 1), AbortToken),
            "time job tree delete" => async () => await harness.Store.RemoveTimeJobsAsync([jobId], AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, "Unknown write."),
        };

        await act.Should().ThrowAsync<RetryLimitExceededException>();
        attempts.Should().Be(1, "the store must not multiply retries after EF's execution strategy already exhausted");
    }

    [Fact]
    public async Task should_keep_the_fingerprint_written_between_attempts_when_an_edit_retries_a_deadlock()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var (_, cronId, _) = await harness.SeedFailedRunsAsync(isPaused: false, AbortToken);
        await harness.ExecuteSqlAsync("UPDATE CronJobs SET EvaluationFingerprint = 'stale'", AbortToken);
        var edited = await _GraceEditWithoutFingerprintAsync(harness, cronId);

        var result = await _EditThroughADeadlockAsync(
            harness,
            edited,
            "UPDATE CronJobs SET EvaluationFingerprint = 'newer'"
        );

        result.Should().NotBeNull();
        result![0].Should().BeSameAs(edited);
        edited.EvaluationFingerprint.Should().Be("newer");
        edited.ScheduleRevision.Should().Be(1);
        var stored = (await harness.Store.GetCronJobByIdAsync(cronId, AbortToken))!;
        stored.EvaluationFingerprint.Should().Be("newer", "the first attempt's read was rolled back with it");
        stored.ScheduleRevision.Should().Be(1);
    }

    [Fact]
    public async Task should_leave_the_callers_definition_unchanged_when_a_retried_edit_loses_the_revision()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var (_, cronId, _) = await harness.SeedFailedRunsAsync(isPaused: false, AbortToken);
        await harness.ExecuteSqlAsync("UPDATE CronJobs SET EvaluationFingerprint = 'stale'", AbortToken);
        var edited = await _GraceEditWithoutFingerprintAsync(harness, cronId);
        var updatedAt = edited.UpdatedAt;

        var result = await _EditThroughADeadlockAsync(harness, edited, "UPDATE CronJobs SET ScheduleRevision = 7");

        result.Should().BeNull("another edit committed between the attempts");
        edited.ScheduleRevision.Should().Be(0);
        edited.UpdatedAt.Should().Be(updatedAt);
        edited.EvaluationFingerprint.Should().BeNull();
    }

    [Fact]
    public async Task should_run_once_when_the_context_has_no_jobs_dialect()
    {
        await using var harness = await _PlainContextHarness.CreateAsync(dialect: null, AbortToken);
        var attempts = 0;
        harness.Interceptor.OnReaderExecuting = harness.Interceptor.OnNonQueryExecuting = () =>
        {
            Interlocked.Increment(ref attempts);
            throw new _FakeDeadlockException();
        };

        var read = () => harness.Store.GetCronJobByIdAsync(harness.CronJobId, AbortToken);
        var write = () => harness.Store.PauseCronJobAsync(harness.CronJobId, _Now, AbortToken);

        await read.Should().ThrowAsync<_FakeDeadlockException>();
        attempts.Should().Be(1, "nothing classifies the read's failure as a deadlock");
        await write.Should().ThrowAsync<_FakeDeadlockException>();
        attempts.Should().Be(2, "nothing classifies the write's failure as a deadlock");

        harness.Interceptor.OnReaderExecuting = harness.Interceptor.OnNonQueryExecuting = null;
        (await read())!.IsPaused.Should().BeFalse();
        (await write())!.IsPaused.Should().BeTrue();
    }

    [Fact]
    public async Task should_refuse_a_dialect_that_does_not_match_the_provider()
    {
        await using var harness = await _PlainContextHarness.CreateAsync(PostgreSqlDialect.Instance, AbortToken);
        var commands = 0;
        harness.Interceptor.OnReaderExecuting = harness.Interceptor.OnNonQueryExecuting = () =>
            Interlocked.Increment(ref commands);

        var read = () => harness.Store.GetCronJobByIdAsync(harness.CronJobId, AbortToken);
        var write = () => harness.Store.PauseCronJobAsync(harness.CronJobId, _Now, AbortToken);

        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not match*");
        await write.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not match*");
        commands.Should().Be(0);
    }

    [Fact]
    public async Task should_retry_checkpoint_save_when_a_statement_loses_a_deadlock()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var jobId = Guid.NewGuid();
        await harness.SeedRunningTimeJobAsync(jobId, "node-a", AbortToken);
        var writes = 0;
        harness.OnNonQueryExecuting = () =>
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };

        var saved = await harness
            .Store.SaveJobCheckpointAsync(
                JobValueOwnerKind.TimeJob,
                jobId,
                claimGeneration: 1,
                name: "cursor",
                version: "1",
                payload: [1, 2, 3],
                maxKeysPerRow: 8,
                AbortToken
            )
            .Bounded();

        saved.Should().BeTrue();
        writes.Should().BeGreaterThan(1, "checkpoint save must retry after a transient deadlock");
        var stored = await harness.Store.GetJobCheckpointAsync(JobValueOwnerKind.TimeJob, jobId, "cursor", AbortToken);
        stored.Should().NotBeNull();
        stored!.Payload.Should().Equal(1, 2, 3);
    }

    [Fact]
    public async Task should_retry_restamp_changes_when_statement_loses_a_deadlock()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var (jobId, _, _) = await harness.SeedFailedRunsAsync(isPaused: false, AbortToken);
        var writes = 0;
        harness.OnNonQueryExecuting = () =>
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };

        var writer = (ICoordinatedJobWriter<TimeJobEntity, CronJobEntity>)harness.Store;
        await writer.RestampChangesAsync(JobChangeKind.TimeJob, [jobId], AbortToken).Bounded();

        writes.Should().BeGreaterThan(1, "post-commit change restamp must retry transient deadlocks");
    }

    [Fact]
    public async Task should_retry_restamp_workflow_instance_change_when_statement_loses_a_deadlock()
    {
        await using var harness = await _SqliteHarness.CreateAsync(AbortToken);
        var workflowId = Guid.NewGuid();
        await using (var db = harness.CreateRawContext())
        {
            db.Set<JobWorkflowInstanceEntity>()
                .Add(
                    new JobWorkflowInstanceEntity
                    {
                        Id = workflowId,
                        Name = "wf-restamp",
                        RootFunction = "wf.root",
                        Status = JobWorkflowStatus.Running,
                        CreatedAt = _Now,
                        ChangedAt = _Now,
                    }
                );
            await db.SaveChangesAsync(AbortToken);
        }

        var writes = 0;
        harness.OnNonQueryExecuting = () =>
        {
            if (Interlocked.Increment(ref writes) == 1)
            {
                throw new _FakeDeadlockException();
            }
        };

        var writer = (ICoordinatedJobWriter<TimeJobEntity, CronJobEntity>)harness.Store;
        await writer.RestampWorkflowInstanceChangeAsync(workflowId, AbortToken).Bounded();

        writes.Should().BeGreaterThan(1, "post-commit workflow instance restamp must retry transient deadlocks");
    }

    [Fact]
    public void should_classify_sql_server_1205_and_postgresql_40P01_as_deadlock()
    {
        var pgDeadlock = new PostgresException(
            "deadlock detected",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.DeadlockDetected
        );
        var pgSerialization = new PostgresException(
            "could not serialize access",
            "ERROR",
            "ERROR",
            PostgresErrorCodes.SerializationFailure
        );
        var sqlServerDeadlock = _CreateSqlServerDeadlockException();

        PostgreSqlDialect.Instance.Classify(pgDeadlock).Should().Be(SqlErrorKind.Deadlock);
        PostgreSqlDialect.Instance.Classify(pgSerialization).Should().Be(SqlErrorKind.SerializationConflict);
        SqlServerDialect.Instance.Classify(sqlServerDeadlock).Should().Be(SqlErrorKind.Deadlock);
    }

    // Changing only the recovery grace bumps the revision without needing an occurrence factory.
    private static async Task<CronJobEntity> _GraceEditWithoutFingerprintAsync(_SqliteHarness harness, Guid cronId)
    {
        var edited = (await harness.Store.GetCronJobByIdAsync(cronId, AbortToken))!;
        edited.MissedRunGraceSeconds = 30;
        edited.EvaluationFingerprint = null;
        return edited;
    }

    // The first attempt loses its last read, after it applied the edit; the other write commits before the second one.
    private static async Task<CronJobEntity[]?> _EditThroughADeadlockAsync(
        _SqliteHarness harness,
        CronJobEntity edited,
        string writeBetweenAttempts
    )
    {
        var reads = 0;
        harness.OnReaderExecuting = () =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                throw new _FakeDeadlockException();
            }
        };
        var openings = 0;
        harness.OnConnectionOpeningAsync = ct =>
            Interlocked.Increment(ref openings) == 2
                ? harness.ExecuteSqlAsync(writeBetweenAttempts, ct)
                : Task.CompletedTask;

        var result = await harness
            .Store.UpdateCronJobsAtomicallyAsync(
                [
                    new CronJobAtomicUpdate<CronJobEntity>(
                        edited,
                        ExpectedScheduleRevision: 0,
                        NextOccurrenceFactory: null
                    ),
                ],
                _Now,
                AbortToken
            )
            .Bounded();

        reads.Should().BeGreaterThan(2, "the edit runs again after the deadlock");
        return result;
    }

    private async Task<bool> _RunOperatorWriteAsync(
        _SqliteHarness harness,
        string write,
        Guid jobId,
        Guid cronId,
        Guid occurrenceId
    )
    {
        var store = harness.Store;
        switch (write)
        {
            case "requeue time job":
                return await store.RequeueTimeJobAsync(jobId, traceParent: null, AbortToken)
                    == JobRequeueOutcome.Requeued;
            case "requeue cron occurrence":
                return await store.RequeueCronJobOccurrenceAsync(occurrenceId, traceParent: null, AbortToken)
                    == JobRequeueOutcome.Requeued;
            case "pause definition":
                return (await store.PauseCronJobAsync(cronId, _Now, AbortToken))!.IsPaused;
            case "resume definition":
                var resumed = await store.ResumeCronJobAsync(
                    cronId,
                    expectedScheduleRevision: 0,
                    anchor => new CronJobOccurrenceEntity<CronJobEntity>
                    {
                        Id = Guid.NewGuid(),
                        CronJobId = cronId,
                        ScheduledAt = anchor.AddMinutes(1),
                    },
                    _Now,
                    AbortToken
                );
                return !resumed!.IsPaused;
            case "edit definition":
                var definition = (await store.GetCronJobByIdAsync(cronId, AbortToken))!;
                definition.Description = "edited";
                var edited = await store.UpdateCronJobsAtomicallyAsync(
                    [
                        new CronJobAtomicUpdate<CronJobEntity>(
                            definition,
                            ExpectedScheduleRevision: 0,
                            NextOccurrenceFactory: null
                        ),
                    ],
                    _Now,
                    AbortToken
                );
                return edited is [{ Description: "edited" }];
            case "delete definition":
                return await store.RemoveCronJobsAsync([cronId], AbortToken) > 0;
            case "delete idle definition":
                return await store.RemoveIdleCronJobAsync(cronId, AbortToken) is not null;
            case "delete occurrence":
                return await store.RemoveCronJobOccurrencesAsync([occurrenceId], AbortToken) > 0;
            case "delete unchanged occurrence":
                var changedAt = await harness.ReadOccurrenceChangedAtAsync(occurrenceId, AbortToken);
                return await store.RemoveCronJobOccurrenceIfUnchangedAsync(occurrenceId, changedAt, AbortToken);
            default:
                throw new ArgumentOutOfRangeException(nameof(write), write, "Unknown operator write.");
        }
    }

    private static SqlException _CreateSqlServerDeadlockException()
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var errorCtor = typeof(SqlError)
            .GetConstructors(flags)
            .First(c =>
            {
                var p = c.GetParameters();
                return p.Length == 9 && p[7].ParameterType == typeof(int) && p[8].ParameterType == typeof(Exception);
            });
        var error = errorCtor.Invoke([
            1205,
            (byte)51,
            (byte)13,
            "unit-test",
            "Deadlock victim",
            string.Empty,
            1,
            0,
            null,
        ]);
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), flags, null, null, null)!;
        typeof(SqlErrorCollection).GetMethod("Add", flags)!.Invoke(errors, [error]);
        var create = typeof(SqlException).GetMethod(
            "CreateException",
            BindingFlags.Static | BindingFlags.NonPublic,
            null,
            [typeof(SqlErrorCollection), typeof(string)],
            null
        )!;
        return (SqlException)create.Invoke(null, [errors, "10.0.0"])!;
    }

    private sealed class _FakeDeadlockException() : DbException("simulated deadlock");

    private sealed class _FakeCancelledCommandException() : DbException("Operation cancelled by user.");

    private sealed class _MutableOwnerIdentity : IJobsOwnerIdentity
    {
        public string DisplayOwner => "deadlock-unit-node@1";

        public bool IsLive { get; set; } = true;

        public CancellationToken MembershipLostToken => CancellationToken.None;

        public CancellationToken GetMembershipLostToken(string? claimOwner) => MembershipLostToken;

        public ValueTask<bool> WaitForMembershipAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);

        public bool TryGetStampOwner([NotNullWhen(true)] out string? owner)
        {
            if (IsLive)
            {
                owner = DisplayOwner;
                return true;
            }

            owner = null;
            return false;
        }
    }

    private sealed class _SqliteHarness : IAsyncDisposable
    {
        private readonly string _dbPath;
        private readonly ServiceProvider _services;
        private readonly DbContextOptions<JobsDbContext> _options;
        private readonly _FaultingInterceptor _interceptor;
        private readonly _DeadlockDialect _dialect;
        private readonly _ContextFactory _factory;

        private _SqliteHarness(
            string dbPath,
            ServiceProvider services,
            DbContextOptions<JobsDbContext> options,
            _FaultingInterceptor interceptor,
            _DeadlockDialect dialect,
            _ContextFactory factory,
            _MutableOwnerIdentity owner,
            JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity> store
        )
        {
            _dbPath = dbPath;
            _services = services;
            _options = options;
            _interceptor = interceptor;
            _dialect = dialect;
            _factory = factory;
            Owner = owner;
            Store = store;
        }

        public _MutableOwnerIdentity Owner { get; }

        public JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity> Store { get; }

        public Action? OnConnectionOpening
        {
            set => _interceptor.OnConnectionOpening = value;
        }

        public Func<CancellationToken, Task>? OnConnectionOpeningAsync
        {
            set => _interceptor.OnConnectionOpeningAsync = value;
        }

        public Action? OnReaderExecuting
        {
            set => _interceptor.OnReaderExecuting = value;
        }

        public Action? OnNonQueryExecuting
        {
            set => _interceptor.OnNonQueryExecuting = value;
        }

        public Action? OnDeadlockClassified
        {
            set => _dialect.OnDeadlockClassified = value;
        }

        public JobsDbContext? PinnedCallerContext
        {
            set => _factory.PinnedContext = value;
        }

        public JobsDbContext CreateRawContext() => new(_options);

        public static async Task<_SqliteHarness> CreateAsync(
            CancellationToken ct,
            SchedulerOptionsBuilder? schedulerOptions = null,
            TimeProvider? retryClock = null
        )
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"headless-jobs-deadlock-{Guid.NewGuid():N}.db");
            var dialect = new _DeadlockDialect(SqliteDialect.Instance);
            var interceptor = new _FaultingInterceptor();
            var services = new ServiceCollection()
                .AddEntityFrameworkSqlite()
                .AddSingleton(new JobsEfCoreOptionBuilder<TimeJobEntity, CronJobEntity>())
                .AddSingleton(new JobsStorageOptions())
                .AddSingleton(new JobsSqlDialect(dialect))
                .BuildServiceProvider();

            var options = new DbContextOptionsBuilder<JobsDbContext>()
                .UseSqlite($"Data Source={dbPath};Pooling=False")
                .UseApplicationServiceProvider(services)
                .AddInterceptors(interceptor)
                .Options;

            await using (var schema = new JobsDbContext(options))
            {
                await schema.Database.EnsureCreatedAsync(ct);
            }

            var clock = new FakeTimeProvider(_Now);
            var owner = new _MutableOwnerIdentity();
            var opts = schedulerOptions ?? new SchedulerOptionsBuilder();
            var guids = new SequentialGuidGenerator(SequentialGuidType.Version7);
            var factory = new _ContextFactory(options);
            var store = new JobsEfCorePersistenceProvider<JobsDbContext, TimeJobEntity, CronJobEntity>(
                factory,
                options,
                clock,
                guids,
                owner,
                opts,
                cache: null,
                new EfCoreCasJobsClaimStrategy<JobsDbContext, TimeJobEntity, CronJobEntity>(
                    factory,
                    clock,
                    guids,
                    owner,
                    opts
                ),
                NullLogger.Instance,
                autonomousRetryClock: retryClock
            );

            return new _SqliteHarness(dbPath, services, options, interceptor, dialect, factory, owner, store);
        }

        public async Task SeedRunningTimeJobAsync(Guid id, string owner, CancellationToken ct)
        {
            await using var ctx = new JobsDbContext(_options);
            // wall-clock: SQLite lease SQL evaluates strftime against the host UTC clock.
            var now = DateTimeOffset.UtcNow;
            var expiresAt = now.AddMinutes(5);
            await ctx.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO TimeJobs (
                    Id, Function, Description, Status, CreatedAt, UpdatedAt, ChangedAt,
                    Retries, RetryCount, ElapsedMilliseconds, OnNodeDeath,
                    LeaseGeneration, LeaseState, LeaseExpiresAt, LeaseHolder, LeaseTakeoverCount,
                    ContractVersion, CancelRequested
                ) VALUES (
                    {0}, 'unit-fn', 'unit-fn', 'InProgress', {1}, {1}, {1},
                    0, 0, 0, 'Retry',
                    1, 1, {2}, {3}, 0,
                    '1', 0
                );
                """,
                [id, now.UtcDateTime, expiresAt, owner],
                ct
            );
        }

        public Task<TimeJobEntity> SeedReadyJoinAsync(DateTimeOffset scheduledAt, CancellationToken ct) =>
            _SeedAfterItsStepAsync(
                (workflowId, stepId) =>
                    new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        Function = "unit-join",
                        WorkflowId = workflowId,
                        ParentId = stepId,
                        RunCondition = RunCondition.OnSuccess,
                        JoinPolicy = JoinPolicy.AllSucceeded,
                        ScheduledAt = scheduledAt,
                    },
                ct
            );

        public Task<TimeJobEntity> SeedReadyCompletionAsync(CancellationToken ct) =>
            _SeedAfterItsStepAsync(
                (workflowId, _) =>
                    new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        Function = JobContract.WorkflowCompletionFunction,
                        WorkflowId = workflowId,
                        ScheduledAt = FixedInstants.FarFuture,
                    },
                ct
            );

        // The workflow's only step has succeeded, so nothing holds the waiting row back.
        private async Task<TimeJobEntity> _SeedAfterItsStepAsync(
            Func<Guid, Guid, TimeJobEntity> createWaiting,
            CancellationToken ct
        )
        {
            var step = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "unit-step",
                Status = JobStatus.Succeeded,
                WorkflowId = Guid.NewGuid(),
            };
            var waiting = createWaiting(step.WorkflowId.Value, step.Id);
            await using var ctx = new JobsDbContext(_options);
            ctx.AddRange(step, waiting);
            await ctx.SaveChangesAsync(ct);

            return waiting;
        }

        public async Task<TimeJobEntity> ReadTimeJobAsync(Guid id, CancellationToken ct)
        {
            await using var ctx = new JobsDbContext(_options);
            return await ctx.Set<TimeJobEntity>().AsNoTracking().SingleAsync(x => x.Id == id, ct);
        }

        public async Task SeedRunningCronOccurrenceAsync(
            Guid cronId,
            Guid occurrenceId,
            string owner,
            CancellationToken ct
        )
        {
            await using var ctx = new JobsDbContext(_options);
            // wall-clock: SQLite lease SQL evaluates strftime against the host UTC clock.
            var now = DateTimeOffset.UtcNow;
            var expiresAt = now.AddMinutes(5);
            await ctx.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO CronJobs (
                    Id, Function, Description, Expression, IsPaused, ScheduleRevision, Retries,
                    CreatedAt, UpdatedAt, ChangedAt, OnNodeDeath, ReconciledThrough, NextDueAt,
                    MissedRunGraceSeconds, OnMissedRun, ContractVersion, OnOverlap
                ) VALUES (
                    {0}, 'unit-cron', 'unit-cron', '* * * * *', 0, 0, 0,
                    {1}, {1}, {1}, 'Retry', {1}, {1},
                    0, 'Coalesce', '1', 'Allow'
                );
                INSERT INTO CronJobOccurrences (
                    Id, CronJobId, Function, ScheduledAt, Status, CreatedAt, UpdatedAt, ChangedAt,
                    RetryCount, ElapsedMilliseconds, OnNodeDeath,
                    LeaseGeneration, LeaseState, LeaseExpiresAt, LeaseHolder, LeaseTakeoverCount,
                    ContractVersion, Disposition
                ) VALUES (
                    {2}, {0}, 'unit-cron', {1}, 'InProgress', {1}, {1}, {1},
                    0, 0, 'Retry',
                    1, 1, {3}, {4}, 0,
                    '1', 'Accounted'
                );
                """,
                [cronId, now.UtcDateTime, occurrenceId, expiresAt, owner],
                ct
            );
        }

        public async Task ExecuteSqlAsync(string sql, CancellationToken ct)
        {
            await using var ctx = new JobsDbContext(_options);
            await ctx.Database.ExecuteSqlRawAsync(sql, ct);
        }

        public async Task ExpireLeasesAsync(CancellationToken ct)
        {
            await using var ctx = new JobsDbContext(_options);
            await ctx.Database.ExecuteSqlRawAsync(
                """
                UPDATE TimeJobs SET LeaseExpiresAt = {0};
                UPDATE CronJobOccurrences SET LeaseExpiresAt = {0};
                """,
                [FixedInstants.LongPast],
                ct
            );
        }

        public async Task<(Guid JobId, Guid CronId, Guid OccurrenceId)> SeedFailedRunsAsync(
            bool isPaused,
            CancellationToken ct
        )
        {
            var (jobId, cronId, occurrenceId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await SeedRunningTimeJobAsync(jobId, Owner.DisplayOwner, ct);
            await SeedRunningCronOccurrenceAsync(cronId, occurrenceId, Owner.DisplayOwner, ct);
            await using var ctx = new JobsDbContext(_options);
            await ctx.Database.ExecuteSqlRawAsync(
                """
                UPDATE TimeJobs SET Status = 'Failed';
                UPDATE CronJobOccurrences SET Status = 'Failed';
                UPDATE CronJobs SET IsPaused = {0};
                """,
                [isPaused],
                ct
            );

            return (jobId, cronId, occurrenceId);
        }

        public async Task<DateTimeOffset> ReadOccurrenceChangedAtAsync(Guid occurrenceId, CancellationToken ct)
        {
            await using var ctx = new JobsDbContext(_options);
            return await ctx.Set<CronJobOccurrenceEntity<CronJobEntity>>()
                .Where(x => x.Id == occurrenceId)
                .Select(x => x.ChangedAt)
                .SingleAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }
    }

    // An application context that maps the cron tables itself, without the Jobs model customizer.
    private sealed class _PlainContext(DbContextOptions<_PlainContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var naming = HeadlessStorageNaming.ForProvider(Database.ProviderName);
            modelBuilder.ApplyConfiguration(new CronJobConfigurations<CronJobEntity>("jobs", naming));
            modelBuilder.ApplyConfiguration(new CronJobOccurrenceConfigurations<CronJobEntity>("jobs", naming));
        }
    }

    private sealed class _PlainContextHarness(
        SqliteConnection connection,
        ServiceProvider services,
        DbContextOptions<_PlainContext> options,
        _FaultingInterceptor interceptor
    ) : IDbContextFactory<_PlainContext>, IAsyncDisposable
    {
        public Guid CronJobId { get; } = Guid.NewGuid();

        public _FaultingInterceptor Interceptor { get; } = interceptor;

        public JobsEfCorePersistenceProvider<_PlainContext, TimeJobEntity, CronJobEntity> Store { get; private set; } =
            null!;

        public static async Task<_PlainContextHarness> CreateAsync(ISqlDialect? dialect, CancellationToken ct)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync(ct);
            var services = new ServiceCollection();
            if (dialect is not null)
            {
                services.AddSingleton(new JobsSqlDialect(dialect));
            }

            var provider = services.BuildServiceProvider();
            var interceptor = new _FaultingInterceptor();
            var options = new DbContextOptionsBuilder<_PlainContext>()
                .UseSqlite(connection)
                .UseApplicationServiceProvider(provider)
                .AddInterceptors(interceptor)
                .Options;
            var harness = new _PlainContextHarness(connection, provider, options, interceptor);
            var clock = new FakeTimeProvider(_Now);
            var guids = new SequentialGuidGenerator(SequentialGuidType.Version7);
            var owner = new _MutableOwnerIdentity();
            var scheduler = new SchedulerOptionsBuilder();
            harness.Store = new(
                harness,
                options,
                clock,
                guids,
                owner,
                scheduler,
                cache: null,
                new EfCoreCasJobsClaimStrategy<_PlainContext, TimeJobEntity, CronJobEntity>(
                    harness,
                    clock,
                    guids,
                    owner,
                    scheduler
                ),
                NullLogger.Instance
            );

            await using var context = harness.CreateDbContext();
            await context.Database.EnsureCreatedAsync(ct);
            context.Add(
                new CronJobEntity
                {
                    Id = harness.CronJobId,
                    Function = "unit-cron",
                    Expression = "0 * * * * *",
                }
            );
            await context.SaveChangesAsync(ct);
            return harness;
        }

        public _PlainContext CreateDbContext() => new(options);

        public async ValueTask DisposeAsync()
        {
            await connection.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class _ContextFactory(DbContextOptions<JobsDbContext> options) : IDbContextFactory<JobsDbContext>
    {
        public JobsDbContext? PinnedContext { get; set; }

        public JobsDbContext CreateDbContext() => PinnedContext ?? new JobsDbContext(options);
    }

    private sealed class _FaultingInterceptor : DbCommandInterceptor, IDbConnectionInterceptor
    {
        public Action? OnConnectionOpening { get; set; }

        public Func<CancellationToken, Task>? OnConnectionOpeningAsync { get; set; }

        public Action? OnReaderExecuting { get; set; }

        public Action? OnNonQueryExecuting { get; set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            OnNonQueryExecuting?.Invoke();
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public async ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection,
            ConnectionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default
        )
        {
            OnConnectionOpening?.Invoke();
            if (OnConnectionOpeningAsync is { } asyncHook)
            {
                await asyncHook(cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default
        )
        {
            OnReaderExecuting?.Invoke();
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private sealed class _DeadlockDialect(ISqlDialect inner) : ISqlDialect
    {
        public Action? OnDeadlockClassified { get; set; }

        public string DisplayName => inner.DisplayName;
        public TimeSpan TimestampPrecision => inner.TimestampPrecision;
        public Type ConnectionType => inner.ConnectionType;
        public Type TransactionType => inner.TransactionType;

        public DbConnection CreateConnection(string connectionString) => inner.CreateConnection(connectionString);

        public string Name(string pascalName) => inner.Name(pascalName);

        public string Quote(string identifier) => inner.Quote(identifier);

        public string Qualify(string schema, string identifier) => inner.Qualify(schema, identifier);

        public string NextSequenceValue(string qualifiedSequence) => inner.NextSequenceValue(qualifiedSequence);

        public string BooleanLiteral(bool value) => inner.BooleanLiteral(value);

        public string NewGuid() => inner.NewGuid();

        public string ShiftBySeconds(string instant, string seconds) => inner.ShiftBySeconds(instant, seconds);

        public string NextChangeMarker(string previous) => inner.NextChangeMarker(previous);

        public string Limit(string limitParameter, string? offsetParameter = null) =>
            inner.Limit(limitParameter, offsetParameter);

        public string LikeIgnoringCase(string expression, string patternParameter) =>
            inner.LikeIgnoringCase(expression, patternParameter);

        public string StartsWithOrdinal(string expression, string prefixParameter) =>
            inner.StartsWithOrdinal(expression, prefixParameter);

        public string JsonText(string jsonExpression, string keyParameter) =>
            inner.JsonText(jsonExpression, keyParameter);

        public string ReadWithoutWaiting(string table) => inner.ReadWithoutWaiting(table);

        public string ReadWithoutHoldingLock(string table) => inner.ReadWithoutHoldingLock(table);

        public string ShiftByDuration(string instant, string parameter, bool subtract = false) =>
            inner.ShiftByDuration(instant, parameter, subtract);

        public void AddDuration(DbCommand command, string parameter, TimeSpan duration) =>
            inner.AddDuration(command, parameter, duration);

        public void AddParameter(DbCommand command, string parameter, SqlColumnType type, object? value) =>
            inner.AddParameter(command, parameter, type, value);

        public string KeysetAfter(IReadOnlyList<string> columns, IReadOnlyList<string> parameters) =>
            inner.KeysetAfter(columns, parameters);

        public string InList(string expression, string parameter, SqlColumnType elementType) =>
            inner.InList(expression, parameter, elementType);

        public void AddListParameter<T>(
            DbCommand command,
            string parameter,
            SqlColumnType elementType,
            IReadOnlyCollection<T> values
        ) => inner.AddListParameter(command, parameter, elementType, values);

        public DbParameter CreateListParameter<T>(
            string parameter,
            SqlColumnType elementType,
            IReadOnlyCollection<T> values
        ) => inner.CreateListParameter(parameter, elementType, values);

        public string InTuples(
            IReadOnlyList<string> expressions,
            string parameter,
            IReadOnlyList<SqlColumnType> elementTypes
        ) => inner.InTuples(expressions, parameter, elementTypes);

        public IReadOnlyList<DbParameter> CreateTupleListParameters(
            string parameter,
            IReadOnlyList<SqlColumnType> elementTypes,
            IReadOnlyCollection<IReadOnlyList<object>> rows
        ) => inner.CreateTupleListParameters(parameter, elementTypes, rows);

        public string Render(SqlLockedRead statement) => inner.Render(statement);

        public string Render(SqlFencedTransition statement) => inner.Render(statement);

        public string Render(SqlInsertIfAbsent statement) => inner.Render(statement);

        public string Render(SqlInsertListIfAbsent statement) => inner.Render(statement);

        public string Render(SqlClaimNext statement) => inner.Render(statement);

        public string Render(SqlDeleteBatch statement) => inner.Render(statement);

        public string Render(SqlUpsert statement) => inner.Render(statement);

        public string Render(SqlClockedStatement statement) => inner.Render(statement);

        public string Render(SqlInsert statement) => inner.Render(statement);

        public string Render(SqlLockBatch statement) => inner.Render(statement);

        public string Render(SqlTransactionLock statement) => inner.Render(statement);

        public SqlErrorKind Classify(Exception exception)
        {
            if (
                exception is _FakeDeadlockException
                || (
                    exception is SqliteException sqlite
                    && sqlite.Message.Contains("simulated_deadlock", StringComparison.Ordinal)
                )
            )
            {
                OnDeadlockClassified?.Invoke();
                return SqlErrorKind.Deadlock;
            }

            return inner.Classify(exception);
        }
    }
}
