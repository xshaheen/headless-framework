// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Fencing;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Internal;
using Headless.Jobs.JobsThreadPool;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// A graceful host stop is not a crash: work that has not started stays unstarted, a job the stop interrupts is
/// settled by its node-death policy without spending a retry, and a release lands before the stop returns while the
/// stop budget lasts. Once the budget is spent the stop returns without waiting for the write, so a test that checks
/// only the settled row awaits it: a loaded runner can spend a short budget before the release lands.
/// Each test runs the real scheduler, dispatcher, manager, and in-memory store, and reads the stored row back.
/// </summary>
public sealed class JobsGracefulStopReleaseTests : TestBase
{
    private const string _Function = "graceful.stop";
    private const string _GatedNormalFunction = "graceful.stop.normal.gated";
    private const string _LongRunningFunction = "graceful.stop.long-running";
    private const string _GatedLongRunningFunction = "graceful.stop.long-running.gated";
    private const string _ShutdownReason = "interrupted by host shutdown";
    private static readonly TimeSpan _WaitBudget = TimeSpan.FromSeconds(20);

    // Short enough to keep the suite fast: a job that waits for cancellation is cancelled when this runs out.
    private static readonly TimeSpan _ShutdownTimeout = TimeSpan.FromSeconds(2);

    private static readonly DateTimeOffset _OverdueAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Far past the bound on every stop awaited with Bounded, so a stop that only the host's deadline ends fails there.
    private static readonly TimeSpan _HostDeadlineOutOfReach = TimeSpan.FromMinutes(10);

    private static readonly DateTimeOffset _Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // The scheduler loop sleeps this long when its poll finds nothing due.
    private static readonly TimeSpan _IdleSchedulerSleep = TimeSpan.FromDays(1);

    [Fact]
    public async Task should_release_a_zero_retry_job_uncharged_and_let_the_next_host_run_it_once()
    {
        // given
        var probe = new StopProbe(StopProbeMode.BlockUntilCancelled);
        using var first = _BuildHost(probe);
        await first.StartAsync(AbortToken);
        var id = await _Scheduler(first).EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);
        await probe.Started.WaitAsync(_WaitBudget, AbortToken);

        // when
        await first.StopAsync(AbortToken);

        // then
        var store = _Store(first);
        var released = await _WaitForAsync(store, id, _IsSettled);
        released.Status.Should().Be(JobStatus.Idle);
        released.RetryCount.Should().Be(0, "a graceful stop is not an attempt the job used up");
        released.Lease.State.Should().NotBe(RowLeaseState.Active);
        probe.Invocations.Should().Be(1);

        // and the next host runs it once to completion
        var next = new StopProbe(StopProbeMode.Succeed);
        using var second = _BuildHost(next, store);
        await second.StartAsync(AbortToken);
        try
        {
            await next.Started.WaitAsync(_WaitBudget, AbortToken);
            var done = await _WaitForAsync(store, id, row => row.Status is JobStatus.Succeeded or JobStatus.DueDone);
            done.RetryCount.Should().Be(0);
            next.Invocations.Should().Be(1);
        }
        finally
        {
            await second.StopAsync(AbortToken);
        }
    }

    [Theory]
    [InlineData(NodeDeathPolicy.MarkFailed, JobStatus.Failed)]
    [InlineData(NodeDeathPolicy.Skip, JobStatus.Skipped)]
    public async Task should_settle_an_interrupted_job_by_its_terminal_node_death_policy(
        NodeDeathPolicy policy,
        JobStatus expected
    )
    {
        // given
        var probe = new StopProbe(StopProbeMode.BlockUntilCancelled);
        using var host = _BuildHost(probe);
        await host.StartAsync(AbortToken);
        var id = await _Scheduler(host)
            .EnqueueAsync<StopJob>(o => o.WithRetries(3).WithNodeDeathPolicy(policy), AbortToken);
        await probe.Started.WaitAsync(_WaitBudget, AbortToken);

        // when
        await host.StopAsync(AbortToken);

        // then
        var stored = await _WaitForAsync(_Store(host), id, _IsSettled);
        stored.Status.Should().Be(expected);
        stored.RetryCount.Should().Be(0);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
        (expected == JobStatus.Failed ? stored.ExceptionMessage : stored.SkippedReason).Should().Be(_ShutdownReason);
    }

    [Fact]
    public async Task should_hand_back_queued_work_without_starting_it()
    {
        // given: one worker, busy with a job that runs until it is cancelled, and a second job queued behind it
        var probe = new StopProbe(StopProbeMode.BlockUntilCancelled);
        using var host = _BuildHost(probe, maxConcurrency: 1);
        await host.StartAsync(AbortToken);
        var scheduler = _Scheduler(host);
        var running = await scheduler.EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);
        await probe.Started.WaitAsync(_WaitBudget, AbortToken);
        var queued = await scheduler.EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);

        // when
        await host.StopAsync(AbortToken);

        // then
        probe.Invocations.Should().Be(1, "the queued job must not start once the stop began");
        var store = _Store(host);
        foreach (var id in new[] { running, queued })
        {
            var stored = await _WaitForAsync(store, id, _IsSettled);
            stored.Status.Should().Be(JobStatus.Idle);
            stored.RetryCount.Should().Be(0);
            stored.Lease.State.Should().NotBe(RowLeaseState.Active);
        }
    }

    [Theory]
    [InlineData(NodeDeathPolicy.MarkFailed)]
    [InlineData(NodeDeathPolicy.Skip)]
    public async Task should_reclaim_an_immediate_enqueue_that_lapsed_before_getting_its_function_permit(
        NodeDeathPolicy policy
    )
    {
        var clock = new TimerSignalingFakeTimeProvider(_Now);
        var probe = new StopProbe(StopProbeMode.BlockIgnoringCancellation);
        using var host = _BuildHost(probe, fallbackInterval: TimeSpan.FromHours(1), timeProvider: clock);
        await host.StartAsync(AbortToken);
        var store = _Store(host);
        var scheduler = _Scheduler(host);

        // The scheduler loop's first poll runs once activation opens, after the start returns. A poll that lands on
        // the enqueue can claim the row first, and the loop then dispatches it only after a sleep on this clock, which
        // stays frozen until the job has started. Enqueue once the loop has polled the empty store and gone idle, so
        // the immediate dispatch is the only claim.
        await clock.WhenTimerCreated(_IdleSchedulerSleep).Bounded();

        try
        {
            var running = await scheduler.EnqueueAsync<GatedLongRunningStopJob>(AbortToken);
            await probe.Started.Bounded();
            var waiting = await scheduler.EnqueueAsync<GatedLongRunningStopJob>(
                o => o.WithNodeDeathPolicy(policy),
                AbortToken
            );
            var queued = (await store.GetTimeJobByIdAsync(waiting, AbortToken))!;

            // Keep the holder's lease live across the waiting claim's expiry, then run just the store's sweeps.
            clock.Advance(TimeSpan.FromMinutes(2));
            var live = (await store.GetTimeJobByIdAsync(running, AbortToken))!;
            var renewed = await store.RenewTimeJobLeaseAsync(
                JobsLeaseTables.TimeJob(running, live.Lease.Generation),
                live.Lease.Holder!,
                cancellationToken: AbortToken
            );
            renewed.Should().Be(JobLeaseRenewalResult.Active);
            clock.Advance(TimeSpan.FromMinutes(4));
            await store.ReclaimStalledTimeJobsAsync(AbortToken);
            await store.QueueTimedOutTimeJobsAsync(AbortToken).ToArrayAsync(AbortToken);

            // The host's own fallback pass runs on this clock too and may take the lapsed claim before the call
            // above does, which then returns nothing. Either way the stored row carries the outcome.
            queued.Status.Should().Be(JobStatus.Queued);
            var freshClaim = (await store.GetTimeJobByIdAsync(waiting, AbortToken))!;
            freshClaim.Status.Should().Be(JobStatus.Queued);
            freshClaim.Lease.Generation.Should().BeGreaterThan(queued.Lease.Generation);
            freshClaim.RetryCount.Should().Be(0);
            probe.Invocations.Should().Be(1);
        }
        finally
        {
            probe.Release();
            await host.StopAsync(AbortToken);
        }
    }

    [Fact]
    public async Task should_cancel_at_the_release_window_and_release_before_the_stop_budget_ends()
    {
        // given: a four-second stop budget keeps a two-second release window (half the budget)
        var budget = TimeSpan.FromSeconds(4);
        var releaseWindow = TimeSpan.FromSeconds(2);
        var stopClock = new TimerSignalingFakeTimeProvider();
        var probe = new StopProbe(StopProbeMode.BlockUntilCancelled);
        using var host = _BuildHost(
            probe,
            stopBudget: budget,
            hostShutdownTimeout: _HostDeadlineOutOfReach,
            stopClock: stopClock
        );
        await host.StartAsync(AbortToken);
        var id = await _Scheduler(host).EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);
        await probe.Started.WaitAsync(_WaitBudget, AbortToken);
        var executions = host.Services.GetRequiredService<JobsTaskScheduler>().ExecutionCancellationToken;

        // when: the stop waits for the running job, and time reaches the last instant before the release window
        var stop = host.StopAsync(AbortToken);
        await stopClock.WhenTimerCreated(budget - releaseWindow).Bounded();
        stopClock.Advance(budget - releaseWindow - TimeSpan.FromMilliseconds(1));

        // then: the job still runs. The timer is not due, so nothing can be cancelling it behind this check.
        executions.IsCancellationRequested.Should().BeFalse();
        probe.WasCancelled.Should().BeFalse();

        // and the release window cancels it. The clock then stands still, so the stop returns because the release
        // landed and not because the rest of the budget ran out.
        stopClock.Advance(TimeSpan.FromMilliseconds(1));
        await stop.Bounded();
        probe.WasCancelled.Should().BeTrue();

        // and its uncharged release had committed when the stop returned
        var stored = await _Store(host).GetTimeJobByIdAsync(id, AbortToken);
        stored!.Status.Should().Be(JobStatus.Idle);
        stored.RetryCount.Should().Be(0);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_end_the_stop_on_the_real_budget_when_the_app_clock_never_moves(bool registeredForAnyKey)
    {
        // given: a frozen app clock and a job that ignores cancellation, so only the budget can end this stop
        var clock = new TimerSignalingFakeTimeProvider(_Now);
        var probe = new StopProbe(StopProbeMode.BlockIgnoringCancellation);
        using var host = _BuildHost(
            probe,
            stopBudget: TimeSpan.FromMilliseconds(200),
            hostShutdownTimeout: _HostDeadlineOutOfReach,
            timeProvider: clock,
            anyKeyClock: registeredForAnyKey ? clock : null
        );
        await host.StartAsync(AbortToken);

        // Only the immediate dispatch can run the job while the clock is frozen, so let the loop go idle first.
        await clock.WhenTimerCreated(_IdleSchedulerSleep).Bounded();

        try
        {
            await _Scheduler(host).EnqueueAsync<StopJob>(AbortToken);
            await probe.Started.Bounded();

            // when, then: a budget measured on the app clock would never run out
            await host.StopAsync(AbortToken).Bounded();
            clock.GetUtcNow().Should().Be(_Now);
            host.Services.GetRequiredService<JobsTaskScheduler>()
                .ExecutionCancellationToken.IsCancellationRequested.Should()
                .BeTrue();
        }
        finally
        {
            probe.Release();
        }
    }

    [Fact]
    public async Task should_count_the_stop_budget_from_the_host_stop_when_a_later_service_stops_first()
    {
        // given: a host stop that began, and spent the scheduler's whole budget, before the scheduler's own stop starts,
        // which is what a service stopping ahead of Jobs under the default sequential stop produces
        var budget = TimeSpan.FromSeconds(4);
        var stopClock = new TimerSignalingFakeTimeProvider();
        var probe = new StopProbe(StopProbeMode.BlockUntilCancelled);
        using var host = _BuildHost(
            probe,
            stopBudget: budget,
            hostShutdownTimeout: _HostDeadlineOutOfReach,
            stopClock: stopClock
        );
        await host.StartAsync(AbortToken);
        var id = await _Scheduler(host).EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);
        await probe.Started.WaitAsync(_WaitBudget, AbortToken);

        // when: ApplicationStopping records the budget origin, the budget then elapses, and the scheduler stop begins
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        stopClock.Advance(budget);
        var stop = host.Services.GetRequiredService<JobsSchedulerBackgroundService>().StopAsync(AbortToken);

        // then: the scheduler cancels before its first yield. Counting the budget from its own stop would first wait
        // out a fresh finish window, leaving the token live here. Checking the token itself, not when the cancelled
        // job's continuation runs, keeps a loaded runner from deciding the result.
        var taskScheduler = host.Services.GetRequiredService<JobsTaskScheduler>();
        taskScheduler.ExecutionCancellationToken.IsCancellationRequested.Should().BeTrue();
        await stop.Bounded();

        // and the cancelled job's uncharged release lands. With the budget already spent the scheduler's stop returns
        // without waiting for that write, so the row is awaited here instead of read the moment the stop returns.
        var stored = await _WaitForAsync(_Store(host), id, _IsSettled);
        stored.Status.Should().Be(JobStatus.Idle);
        stored.RetryCount.Should().Be(0);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task should_drain_a_job_the_fallback_sweep_dispatched_like_a_scheduler_dispatched_one()
    {
        // given: an overdue row written straight to the store, so the sleeping scheduler loop is never woken for it
        // and only the fallback sweep can dispatch it
        // A long stop budget keeps the release window, which cancels running jobs, far from the observation below, so
        // a slow runner cannot cancel the job before the test releases it.
        var probe = new StopProbe(StopProbeMode.BlockUntilReleased);
        using var host = _BuildHost(
            probe,
            stopBudget: TimeSpan.FromSeconds(20),
            hostShutdownTimeout: TimeSpan.FromSeconds(30),
            fallbackInterval: TimeSpan.FromMilliseconds(200)
        );
        await host.StartAsync(AbortToken);
        var store = _Store(host);
        var pool = host.Services.GetRequiredService<JobsTaskScheduler>();
        var id = Guid.NewGuid();
        await store.AddTimeJobsAsync(
            [
                new TimeJobEntity
                {
                    Id = id,
                    Function = _Function,
                    ScheduledAt = _OverdueAt,
                    Retries = 0,
                },
            ],
            AbortToken
        );
        await probe.Started.WaitAsync(_WaitBudget, AbortToken);

        // when: the host stops while the job is still running, and the job finishes inside the stop budget
        var stop = host.StopAsync(AbortToken);
        await Eventually.UntilAsync(() => pool.IsDraining, _WaitBudget, cancellationToken: AbortToken);
        probe.WasCancelled.Should().BeFalse("a running job keeps running until the release window opens");
        probe.Release();
        await stop;

        // then
        probe.WasCancelled.Should().BeFalse();
        var stored = await store.GetTimeJobByIdAsync(id, AbortToken);
        stored!.Status.Should().BeOneOf(JobStatus.Succeeded, JobStatus.DueDone);
        stored.RetryCount.Should().Be(0);
        probe.Invocations.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_release_a_claimed_long_running_job_still_waiting_to_start_uncharged(
        bool waitsOnFunctionGate
    )
    {
        // given: a long-running run that ignores cancellation past the stop budget holds either its function's only
        // permit or the pool's only long-running slot, and a second run is already claimed and waiting behind it. The
        // long-running slots follow the worker count, so four workers leave the gated run a free slot to wait in.
        var probe = new StopProbe(StopProbeMode.BlockIgnoringCancellation);
        using var host = _BuildHost(probe, maxConcurrency: waitsOnFunctionGate ? 4 : 1);
        await host.StartAsync(AbortToken);
        var scheduler = _Scheduler(host);
        var store = _Store(host);
        var waiting = Guid.Empty;
        TimeJobEntity stored;
        try
        {
            if (waitsOnFunctionGate)
            {
                await scheduler.EnqueueAsync<GatedLongRunningStopJob>(o => o.WithRetries(3), AbortToken);
            }
            else
            {
                await scheduler.EnqueueAsync<LongRunningStopJob>(o => o.WithRetries(3), AbortToken);
            }

            await probe.Started.WaitAsync(_WaitBudget, AbortToken);
            waiting = waitsOnFunctionGate
                ? await scheduler.EnqueueAsync<GatedLongRunningStopJob>(o => o.WithRetries(3), AbortToken)
                : await scheduler.EnqueueAsync<LongRunningStopJob>(o => o.WithRetries(3), AbortToken);
            (await store.GetTimeJobByIdAsync(waiting, AbortToken))!.Status.Should().Be(JobStatus.Queued);

            // when
            await host.StopAsync(AbortToken);

            // The hand-back is read while the running job still holds its slot or permit: releasing it first would let
            // the waiting run reach its own drain check and hand itself back, hiding a stop that failed to free it.
            stored = await _WaitForAsync(store, waiting, _IsSettled);
        }
        finally
        {
            probe.Release();
        }

        // then
        probe.Invocations.Should().Be(1, "the waiting run must not start once the stop began");
        stored.Status.Should().Be(JobStatus.Idle);
        stored.RetryCount.Should().Be(0, "a graceful stop is not an attempt the job used up");
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task should_release_a_claimed_normal_job_parked_on_a_function_gate_uncharged()
    {
        // given: a normal-priority run that ignores cancellation holds its function's only permit, and a second
        // claimed run is parked behind that gate.
        var probe = new StopProbe(StopProbeMode.BlockIgnoringCancellation);
        using var host = _BuildHost(probe, maxConcurrency: 4);
        await host.StartAsync(AbortToken);
        var scheduler = _Scheduler(host);
        var store = _Store(host);
        var pool = host.Services.GetRequiredService<JobsTaskScheduler>();
        Guid waiting;
        TimeJobEntity stored;
        try
        {
            await scheduler.EnqueueAsync<GatedStopJob>(o => o.WithRetries(3), AbortToken);
            await probe.Started.WaitAsync(_WaitBudget, AbortToken);

            waiting = await scheduler.EnqueueAsync<GatedStopJob>(o => o.WithRetries(3), AbortToken);
            await Eventually.UntilAsync(() => pool.ParkedTasks == 1, _WaitBudget, cancellationToken: AbortToken);
            (await store.GetTimeJobByIdAsync(waiting, AbortToken))!.Status.Should().Be(JobStatus.Queued);

            // when
            await host.StopAsync(AbortToken);

            // Read while the holder still blocks so the waiting run cannot piggyback on permit release.
            stored = await _WaitForAsync(store, waiting, _IsSettled);
        }
        finally
        {
            probe.Release();
        }

        // then
        probe.Invocations.Should().Be(1, "the parked run must not start once the stop began");
        stored.Status.Should().Be(JobStatus.Idle);
        stored.RetryCount.Should().Be(0, "a graceful stop is not an attempt the job used up");
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
    }

    [Fact]
    public async Task should_accept_an_enqueue_while_the_scheduler_drains_and_leave_the_job_idle_for_the_next_owner()
    {
        // given: a running job keeps the drain open
        var probe = new StopProbe(StopProbeMode.BlockUntilReleased);
        // Timers stay real, so the enqueue below still wakes the scheduler loop while it drains.
        using var host = _BuildHost(
            probe,
            stopBudget: TimeSpan.FromSeconds(10),
            hostShutdownTimeout: _WaitBudget,
            timeProvider: new FrozenNodeClock(_Now)
        );
        await host.StartAsync(AbortToken);
        var scheduler = _Scheduler(host);
        var store = _Store(host);
        await scheduler.EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);
        await probe.Started.WaitAsync(_WaitBudget, AbortToken);
        var pool = host.Services.GetRequiredService<JobsTaskScheduler>();
        var stop = host.StopAsync(AbortToken);
        Guid enqueued;
        try
        {
            await Eventually.UntilAsync(() => pool.IsDraining, _WaitBudget, cancellationToken: AbortToken);

            // when
            enqueued = await scheduler.EnqueueAsync<StopJob>(o => o.WithRetries(2), AbortToken);
        }
        finally
        {
            probe.Release();
            await stop;
        }

        // then
        probe.Invocations.Should().Be(1, "a job enqueued during the drain must not start on the stopping node");
        var stored = await store.GetTimeJobByIdAsync(enqueued, AbortToken);
        stored!.Status.Should().Be(JobStatus.Idle);
        stored.RetryCount.Should().Be(0);
        stored.Lease.State.Should().NotBe(RowLeaseState.Active);
        stored.ScheduledAt.Should().Be(_Now, "the next owner claims it as soon as it polls");
    }

    [Fact]
    public async Task should_run_a_job_enqueued_after_the_scheduler_was_stopped_and_started_again()
    {
        // given
        var probe = new StopProbe(StopProbeMode.Succeed);
        using var host = _BuildHost(probe);
        await host.StartAsync(AbortToken);
        var hostScheduler = host.Services.GetRequiredService<IJobsHostScheduler>();
        await hostScheduler.StopAsync(AbortToken);
        await hostScheduler.StartAsync(AbortToken);

        // when
        var id = await _Scheduler(host).EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);

        // then
        var done = await _WaitForAsync(_Store(host), id, row => row.Status is JobStatus.Succeeded or JobStatus.DueDone);
        done.RetryCount.Should().Be(0);
        probe.Invocations.Should().Be(1);
        await host.StopAsync(AbortToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_run_a_job_the_stop_handed_back_once_the_scheduler_starts_again(bool startDuringStop)
    {
        // given: one job holds the only worker, and a second one waits behind it when the stop begins
        var probe = new StopProbe(StopProbeMode.BlockUntilReleased);
        using var host = _BuildHost(
            probe,
            maxConcurrency: 1,
            stopBudget: TimeSpan.FromMinutes(1),
            fallbackInterval: TimeSpan.FromMilliseconds(200)
        );
        await host.StartAsync(AbortToken);
        var running = await _Scheduler(host).EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);
        await probe.Started.WaitAsync(_WaitBudget, AbortToken);
        var waiting = await _Scheduler(host).EnqueueAsync<StopJob>(o => o.WithRetries(0), AbortToken);
        var hostScheduler = host.Services.GetRequiredService<IJobsHostScheduler>();

        // when
        var stop = hostScheduler.StopAsync(CancellationToken.None);
        var start = startDuringStop ? hostScheduler.StartAsync(AbortToken) : null;
        probe.Release();
        await stop.WaitAsync(_WaitBudget, AbortToken);
        await (start ?? hostScheduler.StartAsync(AbortToken)).WaitAsync(_WaitBudget, AbortToken);

        // then
        var store = _Store(host);
        foreach (var id in new[] { running, waiting })
        {
            var done = await _WaitForAsync(store, id, row => row.Status is JobStatus.Succeeded or JobStatus.DueDone);
            done.RetryCount.Should().Be(0);
        }

        probe.Invocations.Should().Be(2, "each job runs once");
        await host.StopAsync(AbortToken);
    }

    private static IHost _BuildHost(
        StopProbe probe,
        IJobPersistenceProvider? store = null,
        int maxConcurrency = 4,
        TimeSpan? stopBudget = null,
        TimeSpan? hostShutdownTimeout = null,
        TimeSpan? fallbackInterval = null,
        TimeProvider? timeProvider = null,
        TimeProvider? stopClock = null,
        TimeProvider? anyKeyClock = null
    )
    {
        return new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureServices(services =>
            {
                services.Configure<HostOptions>(options =>
                    options.ShutdownTimeout = hostShutdownTimeout ?? _ShutdownTimeout
                );
                services.AddSingleton(probe);
                if (timeProvider is not null)
                {
                    services.AddSingleton(timeProvider);
                }

                if (stopClock is not null)
                {
                    services.AddKeyedSingleton(JobsKeys.StopClock, stopClock);
                }

                if (anyKeyClock is not null)
                {
                    services.AddKeyedSingleton(KeyedService.AnyKey, anyKeyClock);
                }

                services.AddHeadlessJobs(options =>
                    options
                        .AddModule<StopJobsModule>()
                        .ConfigureScheduler(scheduler =>
                        {
                            scheduler.MaxConcurrency = maxConcurrency;
                            scheduler.ShutdownTimeout = stopBudget ?? _ShutdownTimeout;

                            if (fallbackInterval is { } interval)
                            {
                                scheduler.FallbackIntervalChecker = interval;
                            }
                        })
                );

                if (store is not null)
                {
                    services.AddSingleton(store);
                }
            })
            .Build();
    }

    private static IJobScheduler _Scheduler(IHost host) => host.Services.GetRequiredService<IJobScheduler>();

    private static IJobPersistenceProvider _Store(IHost host) =>
        host.Services.GetRequiredService<IJobPersistenceProvider>();

    // A row the stop is still releasing reads InProgress, or Queued when the scheduler's claim took it; any other status
    // is the settled outcome the test checks.
    private static bool _IsSettled(TimeJobEntity row) => row.Status is not (JobStatus.InProgress or JobStatus.Queued);

    private static async Task<TimeJobEntity> _WaitForAsync(
        IJobPersistenceProvider store,
        Guid id,
        Func<TimeJobEntity, bool> condition
    ) =>
        (
            await Eventually.UntilAsync(
                cancellationToken => store.GetTimeJobByIdAsync(id, cancellationToken),
                row => row is not null && condition(row),
                _WaitBudget,
                TimeSpan.FromMilliseconds(20)
            )
        )!;

    public enum StopProbeMode
    {
        BlockUntilCancelled = 0,
        Succeed = 1,
        BlockUntilReleased = 3,
        BlockIgnoringCancellation = 4,
    }

    public sealed class StopProbe(StopProbeMode mode)
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _invocations;
        private bool _wasCancelled;

        public Task Started => _started.Task;

        public int Invocations => Volatile.Read(ref _invocations);

        // Whether a blocking run observed cancellation.
        public bool WasCancelled => Volatile.Read(ref _wasCancelled);

        public void Release() => _released.TrySetResult();

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _invocations);
            _started.TrySetResult();

            switch (mode)
            {
                case StopProbeMode.Succeed:
                    return;
                default:
                    try
                    {
                        if (mode == StopProbeMode.BlockIgnoringCancellation)
                        {
                            await _released.Task.ConfigureAwait(false);
                            return;
                        }

                        var until =
                            mode == StopProbeMode.BlockUntilReleased
                                ? _released.Task
                                : Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
                        await until.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        Volatile.Write(ref _wasCancelled, true);
                        throw;
                    }

                    return;
            }
        }
    }

    public sealed class StopJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class GatedStopJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class LongRunningStopJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class GatedLongRunningStopJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class StopJobsModule : IJobsModule
    {
        private StopJobsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [_Function] = _Registration(JobPriority.Normal, 0, typeof(StopJob)),
                    [_GatedNormalFunction] = _Registration(JobPriority.Normal, 1, typeof(GatedStopJob)),
                    [_LongRunningFunction] = _Registration(JobPriority.LongRunning, 0, typeof(LongRunningStopJob)),
                    [_GatedLongRunningFunction] = _Registration(
                        JobPriority.LongRunning,
                        1,
                        typeof(GatedLongRunningStopJob)
                    ),
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [_Function] = new(_Function, null, string.Empty, JobPriority.Normal, 0),
                    [_GatedNormalFunction] = new(_GatedNormalFunction, null, string.Empty, JobPriority.Normal, 1),
                    [_LongRunningFunction] = new(_LongRunningFunction, null, string.Empty, JobPriority.LongRunning, 0),
                    [_GatedLongRunningFunction] = new(
                        _GatedLongRunningFunction,
                        null,
                        string.Empty,
                        JobPriority.LongRunning,
                        1
                    ),
                }
            );
        }

        private static JobFunctionRegistration _Registration(JobPriority priority, int maxConcurrency, Type jobType)
        {
            return new()
            {
                CronExpression = string.Empty,
                FailurePolicy = static () => new NoRetryFailurePolicy(),
                Priority = priority,
                Delegate = static async (services, _, cancellationToken) =>
                {
                    await services.GetRequiredService<StopProbe>().RunAsync(cancellationToken);

                    return Result.Success;
                },
                MaxConcurrency = maxConcurrency,
                JobType = jobType,
            };
        }
    }
}
