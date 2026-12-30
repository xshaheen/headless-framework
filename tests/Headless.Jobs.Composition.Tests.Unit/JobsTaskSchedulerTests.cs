// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Headless.Jobs;
using Headless.Jobs.JobsThreadPool;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class JobsTaskSchedulerTests : TestBase
{
    [Fact]
    public async Task queue_async_runs_user_work_on_thread_pool_without_a_synchronization_context()
    {
        await using var scheduler = _Create();
        var completed = _Signal();
        bool? startedOnThreadPool = null;
        SynchronizationContext? contextBeforeAwait = null;
        SynchronizationContext? contextAfterAwait = null;

        await scheduler.QueueAsync(
            async _ =>
            {
                startedOnThreadPool = Thread.CurrentThread.IsThreadPoolThread;
                contextBeforeAwait = SynchronizationContext.Current;
                await Task.Yield();
                contextAfterAwait = SynchronizationContext.Current;
                completed.TrySetResult();
            },
            JobPriority.Normal,
            AbortToken
        );

        await _AwaitAsync(completed);

        startedOnThreadPool.Should().BeTrue();
        contextBeforeAwait.Should().BeNull();
        contextAfterAwait.Should().BeNull();
    }

    [Fact]
    public async Task wait_for_running_tasks_polls_on_real_time_when_the_app_clock_stands_still()
    {
        // The drain poll is a wait for running work, not a schedule a test drives, so it must not stall on a
        // registered clock that never advances: the host's stop would otherwise run out its whole budget.
        await using var scheduler = _Create(timeProvider: new FakeTimeProvider());
        var release = await _BlockSlotAsync(scheduler);

        var drained = scheduler.WaitForRunningTasksAsync(cancellationToken: AbortToken);
        release.TrySetResult();

        (await _AwaitAsync(drained)).Should().BeTrue();
    }

    [Fact]
    public async Task queue_async_does_not_throw_when_the_round_robin_index_wraps_past_int_max()
    {
        await using var scheduler = _Create(maxConcurrency: 2);

        // Seed the round-robin counter just below int.MaxValue so the next enqueues cross the
        // int.MaxValue -> int.MinValue wrap. Before the sign-bit-mask fix, Math.Abs(int.MinValue) threw
        // OverflowException out of QueueAsync on exactly the enqueue that landed on int.MinValue.
        var indexField = typeof(JobsTaskScheduler).GetField(
            "_nextQueueIndex",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        indexField.Should().NotBeNull();
        indexField!.SetValue(scheduler, int.MaxValue - 1);

        var completed = 0;
        var enqueueAcrossWrap = async () =>
        {
            for (var i = 0; i < 4; i++)
            {
                await _QueueAsync(scheduler, () => Interlocked.Increment(ref completed));
            }
        };

        await enqueueAcrossWrap.Should().NotThrowAsync();
        await _DrainAsync(scheduler);
        completed.Should().Be(4);
    }

    [Fact]
    public void worker_fault_restart_delay_grows_exponentially_then_caps()
    {
        var method = typeof(JobsTaskScheduler).GetMethod(
            "_GetWorkerFaultRestartDelay",
            BindingFlags.Static | BindingFlags.NonPublic,
            binder: null,
            [typeof(int)],
            modifiers: null
        );
        method.Should().NotBeNull();

        TimeSpan Delay(int consecutiveFaults) => (TimeSpan)method!.Invoke(null, [consecutiveFaults])!;

        // 100ms base, doubling per consecutive fault, capped at the 30s ceiling with no overflow.
        Delay(1).Should().Be(TimeSpan.FromMilliseconds(100));
        Delay(2).Should().Be(TimeSpan.FromMilliseconds(200));
        Delay(3).Should().Be(TimeSpan.FromMilliseconds(400));
        Delay(4).Should().Be(TimeSpan.FromMilliseconds(800));
        Delay(20).Should().Be(TimeSpan.FromSeconds(30));
        Delay(int.MaxValue).Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task queue_async_allows_nested_queueing_without_exceeding_concurrency()
    {
        await using var scheduler = _Create();
        var nestedCompleted = _Signal();

        await scheduler.QueueAsync(
            _ => _QueueAsync(scheduler, () => nestedCompleted.TrySetResult()),
            JobPriority.Normal,
            AbortToken
        );

        await _AwaitAsync(nestedCompleted);
        await _DrainAsync(scheduler);
    }

    [Fact]
    public async Task queue_async_isolates_failed_work_from_the_next_item()
    {
        await using var scheduler = _Create();

        await scheduler.QueueAsync(
            static _ => Task.FromException(new InvalidOperationException("Expected test failure.")),
            JobPriority.Normal,
            AbortToken
        );
        var nextCompleted = await _QueueSignalAsync(scheduler);

        await _AwaitAsync(nextCompleted);
        await _DrainAsync(scheduler);
    }

    [Fact]
    public async Task long_running_work_keeps_its_dedicated_thread()
    {
        await using var scheduler = _Create();
        var startedOnThreadPool = _Signal<bool>();

        await _QueueAsync(
            scheduler,
            () => startedOnThreadPool.TrySetResult(Thread.CurrentThread.IsThreadPoolThread),
            JobPriority.LongRunning
        );

        (await _AwaitAsync(startedOnThreadPool)).Should().BeFalse();
        await _DrainAsync(scheduler);
    }

    [Fact]
    public async Task dispose_waits_for_active_long_running_work()
    {
        var scheduler = _Create();
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);

        var dispose = scheduler.DisposeAsync().AsTask();

        // Nothing signals that disposal reached its wait for the running job, and a check made right away passes whether
        // or not it waits; only elapsed time shows the task stays pending while the job holds its slot.
        // real-wait: a quiet window, not real time under test; observing it needs a production hook.
        (await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromMilliseconds(50), AbortToken))).Should().NotBe(dispose);

        release.TrySetResult();
        await _AwaitAsync(dispose);
    }

    [Fact]
    public async Task worker_spawned_by_a_caller_does_not_carry_its_ambient_context_into_later_jobs()
    {
        var ambient = new AsyncLocal<string?>();

        // Worker 0 starts in the constructor on a clean context and parks at its gate, so every job runs on
        // worker 1: the worker the ambient caller below spawns.
        await using var scheduler = _Create(maxConcurrency: 2, workerStartGate: static (workerId, cancellationToken) =>
            workerId == 0 ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken) : Task.CompletedTask
        );

        ambient.Value = "request-a";
        TaskCompletionSource firstDone;
        using (var request = new Activity("http-request"))
        {
            request.Start();
            firstDone = await _QueueSignalAsync(scheduler);
        }

        await _AwaitAsync(firstDone);
        ambient.Value = null;
        Activity.Current = null;

        var observed = _Signal<(string? Ambient, Activity? Activity)>();
        await _QueueAsync(scheduler, () => observed.TrySetResult((ambient.Value, Activity.Current)));

        var (seenAmbient, seenActivity) = await _AwaitAsync(observed);
        seenAmbient.Should().BeNull();
        seenActivity.Should().BeNull();
    }

    [Fact]
    public async Task long_running_work_does_not_observe_the_queueing_callers_ambient_context()
    {
        var ambient = new AsyncLocal<string?>();
        await using var scheduler = _Create();
        var observed = _Signal<string?>();

        ambient.Value = "request-a";
        await _QueueAsync(scheduler, () => observed.TrySetResult(ambient.Value), JobPriority.LongRunning);

        (await _AwaitAsync(observed)).Should().BeNull();
    }

    [Fact]
    public async Task parked_long_running_drain_and_drop_continuations_do_not_observe_the_queueing_callers_ambient_context()
    {
        var ambient = new AsyncLocal<string?>();

        // Dropped path: parked long-running admission cancelled before slot opens.
        await using (var dropScheduler = _Create(maxConcurrency: 1, maxLongRunningConcurrency: 1))
        {
            var release = await _BlockSlotAsync(dropScheduler, JobPriority.LongRunning);
            var observedOnDrop = _Signal<string?>();
            using var callerCts = new CancellationTokenSource();

            ambient.Value = "request-drop";
            await dropScheduler.QueueAsync(
                _ => Task.CompletedTask,
                JobPriority.LongRunning,
                callerCts.Token,
                notAdmitted: () =>
                {
                    observedOnDrop.TrySetResult(ambient.Value);
                    return Task.CompletedTask;
                }
            );
            ambient.Value = null;

            await callerCts.CancelAsync();
            (await _AwaitAsync(observedOnDrop)).Should().BeNull();

            release.SetResult();
            await _DrainAsync(dropScheduler);
        }

        // Drained path: parked long-running admission handed back via BeginDrain + CancelExecutionsAsync.
        await using (var drainScheduler = _Create(maxConcurrency: 1, maxLongRunningConcurrency: 1))
        {
            var release = await _BlockSlotAsync(drainScheduler, JobPriority.LongRunning);
            var observedOnDrain = _Signal<string?>();

            ambient.Value = "request-drain";
            await drainScheduler.QueueAsync(
                _ =>
                {
                    observedOnDrain.TrySetResult(ambient.Value);
                    return Task.CompletedTask;
                },
                JobPriority.LongRunning,
                AbortToken
            );
            ambient.Value = null;

            drainScheduler.BeginDrain();
            await drainScheduler.CancelExecutionsAsync();
            (await _AwaitAsync(observedOnDrain)).Should().BeNull();

            release.SetResult();
            await _DrainAsync(drainScheduler);
        }
    }

    [Theory]
    [InlineData(JobPriority.Normal)]
    [InlineData(JobPriority.LongRunning)]
    public async Task queue_async_accepts_work_from_a_caller_that_already_suppressed_flow(JobPriority priority)
    {
        // maxConcurrency 2 makes the enqueue spawn a second worker inside the suppressed scope.
        await using var scheduler = _Create(maxConcurrency: 2);
        var completed = _Signal();

        Task queued;
        using (ExecutionContext.SuppressFlow())
        {
            queued = _QueueAsync(scheduler, () => completed.TrySetResult(), priority);
        }

        await queued;
        await _AwaitAsync(completed);
    }

    [Fact]
    public async Task retired_worker_slots_restart_to_full_concurrency()
    {
        await using var scheduler = _Create(maxConcurrency: 3, idleWorkerTimeout: TimeSpan.FromMilliseconds(25));

        await _RunBlockedWaveAsync(scheduler, workerCount: 3);
        await Eventually.UntilAsync(
            () => scheduler.ActiveWorkers <= 1,
            HeadlessTestTaskExtensions.DefaultTimeout,
            cancellationToken: AbortToken
        );
        await _RunBlockedWaveAsync(scheduler, workerCount: 3);
    }

    [Fact]
    public async Task wait_for_running_tasks_async_waits_for_active_async_work()
    {
        await using var scheduler = _Create(idleWorkerTimeout: TimeSpan.FromMilliseconds(25));
        var release = await _BlockSlotAsync(scheduler);

        (await scheduler.WaitForRunningTasksAsync(TimeSpan.FromMilliseconds(50), AbortToken)).Should().BeFalse();

        release.SetResult();

        await _DrainAsync(scheduler);
        scheduler.ActiveTasks.Should().Be(0);
    }

    [Fact]
    public async Task queue_async_counts_active_async_work_against_max_concurrency()
    {
        await using var scheduler = _Create(maxConcurrency: 2);
        var release = _Signal();
        var twoStarted = _Signal();
        var startedCount = 0;
        var activeCount = 0;
        var maxObservedActive = 0;

        for (var i = 0; i < 5; i++)
        {
            await scheduler.QueueAsync(
                async _ =>
                {
                    _SetMaxObserved(ref maxObservedActive, Interlocked.Increment(ref activeCount));
                    if (Interlocked.Increment(ref startedCount) == 2)
                    {
                        twoStarted.TrySetResult();
                    }

                    await release.Task.ConfigureAwait(false);
                    Interlocked.Decrement(ref activeCount);
                },
                JobPriority.Normal,
                AbortToken
            );
        }

        await _AwaitAsync(twoStarted);

        // The cap is also checked after the release below: every start samples the active count, so a third worker
        // that started late would still push the maximum past two.
        startedCount.Should().Be(2);
        maxObservedActive.Should().BeLessThanOrEqualTo(2);

        release.SetResult();

        await _DrainAsync(scheduler);
        startedCount.Should().Be(5);
        maxObservedActive.Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task queue_async_bounds_long_running_dedicated_threads()
    {
        await using var scheduler = _Create(maxConcurrency: 8, maxLongRunningConcurrency: 2);
        var release = _Signal();
        var twoStarted = _Signal();
        var allStarted = _Signal();
        var startedCount = 0;
        var activeCount = 0;
        var maxObservedActive = 0;

        async Task Work(CancellationToken _)
        {
            _SetMaxObserved(ref maxObservedActive, Interlocked.Increment(ref activeCount));
            var started = Interlocked.Increment(ref startedCount);
            if (started == 2)
            {
                twoStarted.TrySetResult();
            }
            else if (started == 3)
            {
                allStarted.TrySetResult();
            }

            await release.Task.ConfigureAwait(false);
            Interlocked.Decrement(ref activeCount);
        }

        await scheduler.QueueAsync(Work, JobPriority.LongRunning, AbortToken);
        await scheduler.QueueAsync(Work, JobPriority.LongRunning, AbortToken);
        await _AwaitAsync(twoStarted);

        // The third admission parks on the detached lane; QueueAsync itself returns immediately.
        await scheduler.QueueAsync(Work, JobPriority.LongRunning, AbortToken);

        // The cap is also checked after the release below, which samples every start.
        startedCount.Should().Be(2);
        maxObservedActive.Should().Be(2);

        release.SetResult();
        await _AwaitAsync(allStarted);
        await _DrainAsync(scheduler);
        maxObservedActive.Should().BeLessThanOrEqualTo(2);
    }

    [Fact]
    public async Task long_running_admission_honors_capacity_cancellation()
    {
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);

        // A cancelled parked admission is dropped on the detached lane: the work must never run, and the slot it
        // was waiting for must remain claimable by later admissions (no leak, no ghost execution).
        var cancelledRan = false;
        using var capacityCts = new CancellationTokenSource();
        await _QueueAsync(scheduler, () => cancelledRan = true, JobPriority.LongRunning, capacityCts.Token);
        await capacityCts.CancelAsync();

        // Draining below waits until the parked admission is dropped, so a run of it would land before the check.
        release.SetResult();
        await _DrainAsync(scheduler);

        var thirdRan = await _QueueSignalAsync(scheduler, JobPriority.LongRunning);
        await _AwaitAsync(thirdRan);
        cancelledRan.Should().BeFalse();
        await _DrainAsync(scheduler);
    }

    [Fact]
    public async Task long_running_admission_releases_slot_after_work_faults()
    {
        // The dedicated-thread finally in _ExecuteLongRunningWorkAsync must release the permit even when the work
        // throws; otherwise a faulting long-running job would permanently leak its single slot.
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);

        await scheduler.QueueAsync(
            static async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("boom");
            },
            JobPriority.LongRunning,
            AbortToken
        );

        // The fault is swallowed on the dedicated thread. The real release proof is below: if the finally had not
        // released the slot, the second admission would park forever and never run.
        await _DrainAsync(scheduler);

        var secondRan = await _QueueSignalAsync(scheduler, JobPriority.LongRunning);
        await _AwaitAsync(secondRan);
        await _DrainAsync(scheduler);
    }

    [Fact]
    public async Task dispose_drops_a_parked_long_running_admission()
    {
        // A second long-running admission parks in the detached admission lane when the only slot is occupied.
        // DisposeAsync cancels the shutdown token linked into that wait, so the parked admission must be dropped
        // (its work never runs) and disposal must complete rather than hang on the parked waiter.
        var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);

        var droppedRan = false;
        await _QueueAsync(scheduler, () => droppedRan = true, JobPriority.LongRunning);

        var dispose = scheduler.DisposeAsync().AsTask();
        release.SetResult();
        await _AwaitAsync(dispose);

        await _DrainAsync(scheduler);
        droppedRan.Should().BeFalse();
    }

    [Fact]
    public async Task saturated_long_running_admission_does_not_block_queueing_other_work()
    {
        // Regression for the head-of-line hazard: sequential dispatch loops await QueueAsync per batch item, so a
        // saturated long-running pool must not park the caller — ordinary-priority work queued after a blocked
        // long-running admission has to run while that admission is still waiting for a slot.
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);

        // Pre-fix, this call parked the caller on the admission semaphore and the Normal job below was never
        // queued until the slot freed — the exact head-of-line shape of a sequential dispatch batch.
        var parkedStarted = await _QueueSignalAsync(scheduler, JobPriority.LongRunning);
        var normalRan = await _QueueSignalAsync(scheduler);

        // The Normal job runs while the second long-running admission is still parked behind the occupied slot.
        await _AwaitAsync(normalRan);
        parkedStarted.Task.IsCompleted.Should().BeFalse();

        // Freeing the slot admits the parked work; everything drains.
        release.SetResult();
        await _AwaitAsync(parkedStarted);
        await _DrainAsync(scheduler);
    }

    [Fact]
    public async Task saturated_long_running_admission_backlog_is_bounded()
    {
        // The detached admission lane must not accumulate waiters without bound: every claimed job would hold a place
        // and a lease, so admissions beyond two per slot are rejected outright and rely on a later claim.
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);
        var executedCount = 0;

        // Cap is two parked admissions per slot: the first two park, the remaining three are rejected outright.
        for (var i = 0; i < 5; i++)
        {
            await _QueueAsync(scheduler, () => Interlocked.Increment(ref executedCount), JobPriority.LongRunning);
        }

        release.SetResult();
        await _DrainAsync(scheduler);
        executedCount.Should().Be(2);
    }

    [Fact]
    public async Task a_newer_claim_of_a_waiting_long_running_job_takes_its_place_in_a_full_backlog()
    {
        // The scheduler and the post-commit path can both claim one job before it starts. The store then lets only the
        // newer claim start it, so refusing that one at a full backlog left the job with nothing to run it.
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var ran = new ConcurrentQueue<string>();
        var refused = new ConcurrentQueue<string>();

        await _QueueClaimAsync(scheduler, first, generation: 1, "first-1", ran, refused);
        await _QueueClaimAsync(scheduler, second, generation: 1, "second-1", ran, refused);
        await _QueueClaimAsync(scheduler, first, generation: 3, "first-3", ran, refused);
        await _QueueClaimAsync(scheduler, first, generation: 2, "first-2", ran, refused);
        await _QueueClaimAsync(scheduler, Guid.NewGuid(), generation: 1, "third-1", ran, refused);

        refused.Should().Equal("third-1");

        release.SetResult();
        await _DrainAsync(scheduler);
        ran.Should().Equal("first-3", "second-1");

        // A job that left the backlog holds no place in it.
        await _QueueClaimAsync(scheduler, first, generation: 4, "first-4", ran, refused);
        await _DrainAsync(scheduler);
        ran.Should().Equal("first-3", "second-1", "first-4");
        refused.Should().Equal("third-1");
    }

    [Fact]
    public async Task a_burst_of_refused_long_running_jobs_signals_room_once_when_the_backlog_has_room()
    {
        // given: one slot is busy, two jobs wait, and the backlog refuses three more
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var signals = 0;
        var room = _Signal();
        scheduler.OnLongRunningRoom = () =>
        {
            Interlocked.Increment(ref signals);
            room.TrySetResult();
        };
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);
        var (firstWaiting, releaseFirst) = await _QueueBlockerAsync(scheduler, JobPriority.LongRunning);
        var (_, releaseSecond) = await _QueueBlockerAsync(scheduler, JobPriority.LongRunning);

        for (var i = 0; i < 3; i++)
        {
            (await _TryQueueLongRunningAsync(scheduler)).Should().BeFalse();
        }

        Volatile.Read(ref signals).Should().Be(0, "waking a job while the backlog is full only refuses it again");

        // when: the first waiting job takes the slot, which leaves one waiting job for it
        release.SetResult();
        await _AwaitAsync(firstWaiting);
        await _AwaitAsync(room);

        // then: the rest of the backlog drains without another signal
        releaseFirst.SetResult();
        releaseSecond.SetResult();
        await _DrainAsync(scheduler);
        Volatile.Read(ref signals).Should().Be(1);

        // and: a backlog that refused nothing signals nothing
        (await _TryQueueLongRunningAsync(scheduler)).Should().BeTrue();
        await _DrainAsync(scheduler);
        Volatile.Read(ref signals).Should().Be(1);
    }

    [Fact]
    public async Task room_that_frees_while_a_refused_job_is_handed_back_is_signaled_after_the_hand_back()
    {
        // given: a refused job whose row is still being handed back
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var handedBack = false;
        var handedBackAtSignal = _Signal<bool>();
        scheduler.OnLongRunningRoom = () => handedBackAtSignal.TrySetResult(Volatile.Read(ref handedBack));
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);
        await _QueueSignalAsync(scheduler, JobPriority.LongRunning);
        await _QueueSignalAsync(scheduler, JobPriority.LongRunning);

        // when: the whole backlog drains during the hand-back, so no later change can report the room
        await _TryQueueLongRunningAsync(scheduler, async () =>
        {
            release.SetResult();
            await _DrainAsync(scheduler);
            handedBackAtSignal.Task.IsCompleted.Should().BeFalse();
            Volatile.Write(ref handedBack, true);
        });

        // then
        (await _AwaitAsync(handedBackAtSignal)).Should().BeTrue();
    }

    [Fact]
    public async Task room_that_frees_in_a_frozen_pool_is_signaled_once_the_pool_resumes()
    {
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var signals = 0;
        scheduler.OnLongRunningRoom = () => Interlocked.Increment(ref signals);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);
        await _QueueSignalAsync(scheduler, JobPriority.LongRunning);
        await _QueueSignalAsync(scheduler, JobPriority.LongRunning);
        (await _TryQueueLongRunningAsync(scheduler)).Should().BeFalse();

        scheduler.Freeze();
        release.SetResult();
        await _DrainAsync(scheduler);

        Volatile.Read(ref signals).Should().Be(0, "a frozen pool accepts no work");

        // No admission is left to report the room, so the resume does.
        scheduler.Resume();
        Volatile.Read(ref signals).Should().Be(1);
    }

    [Fact]
    public async Task the_caller_of_a_replaced_long_running_claim_cannot_end_the_wait_of_the_newer_one()
    {
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);
        var job = Guid.NewGuid();
        var ran = new ConcurrentQueue<string>();
        var refused = new ConcurrentQueue<string>();
        using var older = new CancellationTokenSource();

        await _QueueClaimAsync(scheduler, job, generation: 1, "older", ran, refused, older.Token);
        await _QueueClaimAsync(scheduler, job, generation: 2, "newest", ran, refused);
        await older.CancelAsync();
        release.SetResult();
        await _DrainAsync(scheduler);

        ran.Should().Equal("newest");
        refused.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_long_running_claim_whose_caller_gave_up_never_starts_and_gives_its_slot_back(
        bool olderCancelsToo
    )
    {
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);
        var job = Guid.NewGuid();
        var ran = new ConcurrentQueue<string>();
        var refused = new ConcurrentQueue<string>();
        using var older = new CancellationTokenSource();
        using var newest = new CancellationTokenSource();

        await _QueueClaimAsync(scheduler, job, generation: 1, "older", ran, refused, older.Token);
        await _QueueClaimAsync(scheduler, job, generation: 2, "newest", ran, refused, newest.Token);
        await newest.CancelAsync();

        if (olderCancelsToo)
        {
            await older.CancelAsync();
        }

        release.SetResult();
        await Eventually.UntilAsync(() => !refused.IsEmpty, cancellationToken: AbortToken);
        await _QueueClaimAsync(scheduler, Guid.NewGuid(), generation: 1, "next", ran, refused);
        await _DrainAsync(scheduler);

        ran.Should().Equal("next");
        refused.Should().Equal("newest");
    }

    [Fact]
    public async Task a_long_running_claim_of_a_new_start_does_not_take_the_place_of_one_the_stop_hands_back()
    {
        await using var scheduler = _Create(maxConcurrency: 2, maxLongRunningConcurrency: 1);
        var release = await _BlockSlotAsync(scheduler, JobPriority.LongRunning);
        var job = Guid.NewGuid();
        var ran = new ConcurrentQueue<string>();
        var refused = new ConcurrentQueue<string>();
        await _QueueClaimAsync(scheduler, job, generation: 1, "stopped", ran, refused);

        // Resume opens the new run and then ends the old one, and the newest registration on a token runs first. So the
        // new claim arrives while the old one still waits.
        var queued = Task.CompletedTask;
        scheduler.BeginDrain();
        await using var registration = scheduler.ExecutionCancellationToken.Register(() =>
            queued = _QueueClaimAsync(scheduler, job, generation: 2, "started", ran, refused)
        );
        scheduler.Resume();
        await queued;

        await Eventually.UntilAsync(() => !ran.IsEmpty, cancellationToken: AbortToken);
        ran.Should().Equal("stopped");

        release.SetResult();
        await _DrainAsync(scheduler);
        ran.Should().Equal("stopped", "started");
        refused.Should().BeEmpty();
    }

    [Fact]
    public async Task queue_async_dispatches_high_then_normal_then_low_priority()
    {
        await using var scheduler = _Create();
        var releaseBlocker = await _BlockSlotAsync(scheduler);
        List<JobPriority> executionOrder = [];

        JobPriority[] priorities = [JobPriority.Low, JobPriority.Normal, JobPriority.High];
        foreach (var priority in priorities)
        {
            await _QueueAsync(scheduler, () => executionOrder.Add(priority), priority);
        }

        releaseBlocker.SetResult();
        await _DrainAsync(scheduler);
        executionOrder.Should().Equal(JobPriority.High, JobPriority.Normal, JobPriority.Low);
    }

    [Fact]
    public async Task queue_async_steals_higher_priority_work_from_other_workers_before_local_low_priority()
    {
        var releaseWorkerOne = _Signal();
        await using var scheduler = _Create(maxConcurrency: 2, workerStartGate: (workerId, cancellationToken) =>
            workerId == 1 ? releaseWorkerOne.Task.WaitAsync(cancellationToken) : Task.CompletedTask
        );

        // Occupy both workers so the follow-up items stay parked in their queues until we release exactly one
        // worker. Worker 1 stays behind the start gate until worker 0 has taken the first blocker.
        var firstBlockerRelease = await _BlockSlotAsync(scheduler);
        var (secondBlockerStarted, secondBlockerRelease) = await _QueueBlockerAsync(scheduler);
        releaseWorkerOne.SetResult();
        await _AwaitAsync(secondBlockerStarted);

        // With both workers parked, round-robin distribution places the single High item on worker 1's local
        // queue and leaves worker 0's local queue holding only a Low item. Releasing worker 0 forces its
        // dequeue to steal the High item from worker 1's queue before it runs its own local Low item.
        var executionOrder = new ConcurrentQueue<string>();
        var highRan = _Signal();

        for (var i = 0; i < 2; i++)
        {
            await _QueueAsync(scheduler, () => executionOrder.Enqueue("Low"), JobPriority.Low);
        }

        await _QueueAsync(
            scheduler,
            () =>
            {
                executionOrder.Enqueue("High");
                highRan.TrySetResult();
            },
            JobPriority.High
        );

        // Release worker 0 only, keeping worker 1 parked, so worker 0 is the sole consumer and the drain
        // order is single-threaded and deterministic.
        firstBlockerRelease.SetResult();
        await _AwaitAsync(highRan);

        executionOrder.TryPeek(out var firstExecuted).Should().BeTrue();
        firstExecuted.Should().Be("High");

        firstBlockerRelease.TrySetResult();
        secondBlockerRelease.TrySetResult();
        await _DrainAsync(scheduler);
        executionOrder.Should().Equal("High", "Low", "Low");
    }

    [Fact]
    public async Task queue_async_capacity_wait_honors_cancellation()
    {
        await using var scheduler = _Create();
        var releaseBlocker = await _BlockSlotAsync(scheduler);

        for (var i = 0; i < 1024; i++)
        {
            await scheduler.QueueAsync(static _ => Task.CompletedTask, JobPriority.Normal, AbortToken);
        }

        using var restartCts = new CancellationTokenSource();
        var capacityWait = scheduler.QueueAsync(static _ => Task.CompletedTask, JobPriority.Normal, restartCts.Token);
        await restartCts.CancelAsync();

        var canceled = false;

        try
        {
            await capacityWait;
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }

        canceled.Should().BeTrue("capacity wait should honor cancellation");

        releaseBlocker.SetResult();
        await _DrainAsync(scheduler);
    }

    [Fact]
    public async Task queue_async_capacity_cancellation_does_not_cancel_admitted_work()
    {
        await using var scheduler = _Create();
        var releaseBlocker = await _BlockSlotAsync(scheduler);
        var admittedRan = _Signal();
        using var capacityCts = new CancellationTokenSource();

        await scheduler.QueueAsync(
            _ =>
            {
                admittedRan.TrySetResult();
                return Task.CompletedTask;
            },
            JobPriority.Normal,
            capacityCts.Token,
            AbortToken
        );
        await capacityCts.CancelAsync();
        releaseBlocker.SetResult();

        await _AwaitAsync(admittedRan);
    }

    [Fact]
    public async Task dispose_while_worker_idles_in_backoff_completes_cleanly()
    {
        // A worker that finished its work parks in the idle backoff delay awaiting the shutdown
        // token. DisposeAsync cancels that token; the resulting OperationCanceledException must
        // not escape the worker's thread-start delegate — an unhandled exception on a manually
        // created thread terminates the whole process.
        var clock = new TimerSignalingFakeTimeProvider();
        var scheduler = _Create(maxConcurrency: 2, timeProvider: clock);

        var executed = await _QueueSignalAsync(scheduler);
        await _AwaitAsync(executed);

        // An idle worker arms one timer when it parks in the backoff delay; the clock is frozen, so it stays parked.
        await clock.WaitForTimerAsync(AbortToken);

        await scheduler.DisposeAsync().AsTask().Bounded();
        scheduler.ActiveWorkers.Should().Be(0);
    }

    [Fact]
    public async Task infrastructure_fault_restart_is_logged_and_rate_limited()
    {
        var timeProvider = new ToggleThrowingTimeProvider { ThrowOnGetTimestamp = true };
        var backoffClock = new TimerSignalingFakeTimeProvider();
        var logger = new FaultCountingLogger();
        await using var scheduler = _Create(
            timeProvider: timeProvider,
            logger: logger,
            faultBackoffClock: backoffClock
        );

        var completed = await _QueueSignalAsync(scheduler);

        // The slot is held until its back-off ends, so it cannot fault again before the clock gets there.
        (await backoffClock.WaitForTimerAsync(AbortToken)).Should().Be(TimeSpan.FromMilliseconds(100));
        backoffClock.Advance(TimeSpan.FromMilliseconds(99));
        logger.Faults.Should().Be(1);
        scheduler.ActiveWorkers.Should().Be(1);
        backoffClock.Advance(TimeSpan.FromMilliseconds(1));

        // The second consecutive fault waits twice as long.
        (await backoffClock.WaitForTimerAsync(AbortToken)).Should().Be(TimeSpan.FromMilliseconds(200));
        logger.Faults.Should().Be(2);
        timeProvider.ThrowOnGetTimestamp = false;
        backoffClock.Advance(TimeSpan.FromMilliseconds(199));
        completed.Task.IsCompleted.Should().BeFalse();
        backoffClock.Advance(TimeSpan.FromMilliseconds(1));

        await _AwaitAsync(completed);
        logger.Faults.Should().Be(2);
    }

    [Fact]
    public async Task infrastructure_fault_restart_backs_off_on_the_real_clock_by_default()
    {
        // The registered clock never advances: a back-off that waited on it would never restart the slot.
        var timeProvider = new ThrowOnceFakeTimeProvider();
        var logger = new FaultCountingLogger();
        await using var scheduler = _Create(timeProvider: timeProvider, logger: logger);

        await _AwaitAsync(await _QueueSignalAsync(scheduler));

        logger.Faults.Should().Be(1);
    }

    private static JobsTaskScheduler _Create(
        int maxConcurrency = 1,
        TimeProvider? timeProvider = null,
        int? maxLongRunningConcurrency = null,
        TimeSpan? idleWorkerTimeout = null,
        ILogger<JobsTaskScheduler>? logger = null,
        Func<int, CancellationToken, Task>? workerStartGate = null,
        TimeProvider? faultBackoffClock = null
    ) =>
        new(
            maxConcurrency: maxConcurrency,
            timeProvider: timeProvider ?? TimeProvider.System,
            maxLongRunningConcurrency: maxLongRunningConcurrency,
            idleWorkerTimeout: idleWorkerTimeout,
            logger: logger,
            workerStartGate: workerStartGate,
            faultBackoffClock: faultBackoffClock
        );

    private static TaskCompletionSource _Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource<T> _Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task _AwaitAsync(TaskCompletionSource signal) =>
        signal.Task.WaitAsync(HeadlessTestTaskExtensions.DefaultTimeout, AbortToken);

    private static Task<T> _AwaitAsync<T>(TaskCompletionSource<T> signal) =>
        signal.Task.WaitAsync(HeadlessTestTaskExtensions.DefaultTimeout, AbortToken);

    private static Task _AwaitAsync(Task task) => task.WaitAsync(HeadlessTestTaskExtensions.DefaultTimeout, AbortToken);

    private static Task<T> _AwaitAsync<T>(Task<T> task) =>
        task.WaitAsync(HeadlessTestTaskExtensions.DefaultTimeout, AbortToken);

    private static async Task _DrainAsync(JobsTaskScheduler scheduler) =>
        (await scheduler.WaitForRunningTasksAsync(HeadlessTestTaskExtensions.DefaultTimeout)).Should().BeTrue();

    private static Task _QueueAsync(
        JobsTaskScheduler scheduler,
        Action work,
        JobPriority priority = JobPriority.Normal,
        CancellationToken? cancellationToken = null
    ) =>
        scheduler.QueueAsync(
            _ =>
            {
                work();
                return Task.CompletedTask;
            },
            priority,
            cancellationToken ?? AbortToken
        );

    private static Task<bool> _TryQueueLongRunningAsync(JobsTaskScheduler scheduler, Func<Task>? notAdmitted = null) =>
        scheduler.QueueAsync(
            _ => Task.CompletedTask,
            JobPriority.LongRunning,
            AbortToken,
            AbortToken,
            notAdmitted: notAdmitted
        );

    private static Task _QueueClaimAsync(
        JobsTaskScheduler scheduler,
        Guid jobId,
        long generation,
        string name,
        ConcurrentQueue<string> ran,
        ConcurrentQueue<string> refused,
        CancellationToken? capacityCancellationToken = null
    ) =>
        scheduler.QueueAsync(
            _ =>
            {
                ran.Enqueue(name);
                return Task.CompletedTask;
            },
            JobPriority.LongRunning,
            capacityCancellationToken ?? AbortToken,
            AbortToken,
            notAdmitted: () =>
            {
                refused.Enqueue(name);
                return Task.CompletedTask;
            },
            claim: new JobExecutionState
            {
                FunctionName = "long-running",
                Type = JobType.TimeJob,
                JobId = jobId,
                ClaimGeneration = generation,
            }
        );

    private static async Task<TaskCompletionSource> _QueueSignalAsync(
        JobsTaskScheduler scheduler,
        JobPriority priority = JobPriority.Normal,
        CancellationToken? cancellationToken = null
    )
    {
        var done = _Signal();
        await _QueueAsync(scheduler, () => done.TrySetResult(), priority, cancellationToken);

        return done;
    }

    private static async Task<(TaskCompletionSource Started, TaskCompletionSource Release)> _QueueBlockerAsync(
        JobsTaskScheduler scheduler,
        JobPriority priority = JobPriority.Normal
    )
    {
        var started = _Signal();
        var release = _Signal();
        await scheduler.QueueAsync(
            async _ =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            priority,
            AbortToken
        );

        return (started, release);
    }

    private static async Task<TaskCompletionSource> _BlockSlotAsync(
        JobsTaskScheduler scheduler,
        JobPriority priority = JobPriority.Normal
    )
    {
        var (started, release) = await _QueueBlockerAsync(scheduler, priority);
        await _AwaitAsync(started);

        return release;
    }

    private static void _SetMaxObserved(ref int target, int value)
    {
        int current;

        while (value > (current = Volatile.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }

    private static async Task _RunBlockedWaveAsync(JobsTaskScheduler scheduler, int workerCount)
    {
        var allStarted = _Signal();
        var release = _Signal();
        var started = 0;

        for (var i = 0; i < workerCount; i++)
        {
            await scheduler.QueueAsync(
                async _ =>
                {
                    if (Interlocked.Increment(ref started) == workerCount)
                    {
                        allStarted.TrySetResult();
                    }

                    await release.Task.ConfigureAwait(false);
                },
                JobPriority.Normal,
                AbortToken
            );
        }

        await _AwaitAsync(allStarted);
        scheduler.ActiveWorkers.Should().Be(workerCount);
        release.TrySetResult();
        await _DrainAsync(scheduler);
    }

    private sealed class FaultCountingLogger : ILogger<JobsTaskScheduler>
    {
        private int _faults;

        public int Faults => Volatile.Read(ref _faults);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (eventId.Id == 3300)
            {
                Interlocked.Increment(ref _faults);
            }
        }
    }

    private sealed class ThrowOnceFakeTimeProvider : FakeTimeProvider
    {
        private int _thrown;

        public override long GetTimestamp() =>
            Interlocked.Exchange(ref _thrown, 1) == 0
                ? throw new InvalidOperationException("Expected test clock failure.")
                : base.GetTimestamp();
    }

    private sealed class ToggleThrowingTimeProvider : TimeProvider
    {
        private int _throwOnGetTimestamp;

        public bool ThrowOnGetTimestamp
        {
            get => Volatile.Read(ref _throwOnGetTimestamp) != 0;
            set => Volatile.Write(ref _throwOnGetTimestamp, value ? 1 : 0);
        }

        public override long GetTimestamp()
        {
            if (ThrowOnGetTimestamp)
            {
                throw new InvalidOperationException("Expected test clock failure.");
            }

            return base.GetTimestamp();
        }
    }
}
