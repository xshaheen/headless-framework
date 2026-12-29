// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Jobs;
using Headless.Jobs.JobsThreadPool;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests;

public sealed class JobsTaskSchedulerWorkerPoolTests : TestBase
{
    private static readonly TimeSpan _Timeout = HeadlessTestTaskExtensions.DefaultTimeout;

    [Fact]
    public async Task idle_scheduler_arms_no_timers()
    {
        var timeProvider = new CountingTimeProvider();
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 4, timeProvider);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await scheduler.QueueAsync(
            _ =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            },
            JobPriority.Normal,
            AbortToken
        );
        await ran.Task.WaitAsync(_Timeout, AbortToken);

        // Every timer on this clock is a worker's park, so the pool is idle once each live worker has armed one and the
        // count holds. A fixed wait let a starved worker finish its spin phase, and park, inside the measured window.
        var before = await _WaitUntilParkedAsync(scheduler, timeProvider);

        // A fake clock fires only timers the pool already armed, so it cannot show a worker re-arming on its own cadence.
        // real-wait: an idle pool must arm no timer over real elapsed time, which only elapsing it can show
        await Task.Delay(TimeSpan.FromSeconds(1), AbortToken);

        // Polling armed a timer every few tens of milliseconds per worker.
        (timeProvider.TimerCount - before).Should().Be(0);
    }

    [Fact]
    public async Task enqueue_wakes_a_parked_worker()
    {
        var timeProvider = new CountingTimeProvider();
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 2, timeProvider);
        await _RunAsync(scheduler, null);
        await _WaitUntilParkedAsync(scheduler, timeProvider);

        for (var i = 0; i < 20; i++)
        {
            await _RunAsync(scheduler, null).WaitAsync(_Timeout, AbortToken);
        }
    }

    [Fact]
    public async Task idle_worker_still_retires_after_the_idle_timeout()
    {
        await using var scheduler = new JobsTaskScheduler(
            maxConcurrency: 3,
            TimeProvider.System,
            idleWorkerTimeout: TimeSpan.FromMilliseconds(50)
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        for (var i = 0; i < 3; i++)
        {
            await scheduler.QueueAsync(
                async _ =>
                {
                    Interlocked.Increment(ref started);
                    await release.Task.Bounded();
                },
                JobPriority.Normal,
                AbortToken
            );
        }

        await Eventually.UntilAsync(() => Volatile.Read(ref started) == 3, _Timeout, cancellationToken: AbortToken);
        release.SetResult();

        await Eventually.UntilAsync(() => scheduler.ActiveWorkers == 1, _Timeout, cancellationToken: AbortToken);
    }

    [Fact]
    public async Task capped_burst_does_not_block_other_functions()
    {
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 4, TimeProvider.System);
        using var gate = new SemaphoreSlim(1, 1);
        var releaseCapped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cappedStarted = 0;
        var uncappedDone = 0;

        for (var i = 0; i < 12; i++)
        {
            await scheduler.QueueAsync(
                async _ =>
                {
                    Interlocked.Increment(ref cappedStarted);
                    await releaseCapped.Task.Bounded();
                },
                JobPriority.Normal,
                AbortToken,
                AbortToken,
                gate
            );
        }

        for (var i = 0; i < 12; i++)
        {
            await scheduler.QueueAsync(
                _ =>
                {
                    Interlocked.Increment(ref uncappedDone);
                    return Task.CompletedTask;
                },
                JobPriority.Normal,
                AbortToken
            );
        }

        // Every uncapped job finishes while the first capped job still holds the only permit. Before the gate moved
        // into the scheduler, the parked capped jobs held all four worker slots and nothing else ran. The uncapped
        // jobs can all finish before the worker that took the permit reaches the capped body, so wait for that too:
        // with the permit never released, no second capped job can start while we wait.
        await Eventually.UntilAsync(
            () =>
                Volatile.Read(ref uncappedDone) == 12
                && Volatile.Read(ref cappedStarted) == 1
                && scheduler.ParkedTasks == 11,
            _Timeout,
            cancellationToken: AbortToken
        );
        Volatile.Read(ref cappedStarted).Should().Be(1);
        scheduler.ParkedTasks.Should().Be(11);

        releaseCapped.SetResult();
        (await scheduler.WaitForRunningTasksAsync(_Timeout, AbortToken)).Should().BeTrue();
        scheduler.ParkedTasks.Should().Be(0);
    }

    [Fact]
    public async Task parked_items_run_in_arrival_order()
    {
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 4, TimeProvider.System);
        using var gate = new SemaphoreSlim(1, 1);
        var order = new ConcurrentQueue<int>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (var i = 0; i < 8; i++)
        {
            var id = i;
            await scheduler.QueueAsync(
                async _ =>
                {
                    order.Enqueue(id);
                    await release.Task.Bounded();
                },
                JobPriority.Normal,
                AbortToken,
                AbortToken,
                gate
            );

            // Wait for the item to run or park so arrival order at the gate equals enqueue order.
            await Eventually.UntilAsync(
                () => order.Count + scheduler.ParkedTasks == id + 1,
                _Timeout,
                cancellationToken: AbortToken
            );
        }

        release.SetResult();
        (await scheduler.WaitForRunningTasksAsync(_Timeout, AbortToken)).Should().BeTrue();
        order.Should().Equal(0, 1, 2, 3, 4, 5, 6, 7);
    }

    [Fact]
    public async Task parked_claims_keep_only_the_newest_generation_in_the_original_fifo_position()
    {
        using var gate = new SemaphoreSlim(1, 1);
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 2, TimeProvider.System);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<int>();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

#pragma warning disable CA2025 // Each caller awaits admission, and the scheduler drains before the gate is disposed.
        Task queueClaim(Guid id, long generation, int marker) =>
            scheduler.QueueAsync(
                _ =>
                {
                    order.Enqueue(marker);
                    return Task.CompletedTask;
                },
                JobPriority.Normal,
                AbortToken,
                AbortToken,
                gate,
                claim: new JobExecutionState
                {
                    FunctionName = "capped",
                    Type = JobType.TimeJob,
                    JobId = id,
                    ClaimGeneration = generation,
                }
            );
#pragma warning restore CA2025

        await scheduler.QueueAsync(
            _ =>
            {
                started.SetResult();
                return release.Task;
            },
            JobPriority.Normal,
            AbortToken,
            AbortToken,
            gate
        );
        await started.Task.Bounded();

        try
        {
            await queueClaim(first, generation: 1, marker: 1);
            await Eventually.UntilAsync(() => scheduler.ParkedTasks == 1, _Timeout, cancellationToken: AbortToken);
            await queueClaim(second, generation: 1, marker: 100);
            await Eventually.UntilAsync(() => scheduler.ParkedTasks == 2, _Timeout, cancellationToken: AbortToken);

            for (var generation = 2; generation <= 5; generation++)
            {
                await queueClaim(first, generation, marker: generation);
            }

            await queueClaim(first, generation: 1, marker: -1);
            await scheduler.QueueAsync(
                _ =>
                {
                    settled.SetResult();
                    return Task.CompletedTask;
                },
                JobPriority.Low,
                AbortToken
            );
            // The other worker checks every Normal lane before this Low marker, which observes the settled counts.
            await settled.Task.Bounded();
            scheduler.ParkedTasks.Should().Be(2);
            scheduler.TotalQueuedTasks.Should().Be(2);
        }
        finally
        {
            release.SetResult();
        }

        (await scheduler.WaitForRunningTasksAsync(_Timeout, AbortToken)).Should().BeTrue();
        order.Should().Equal(5, 100);
    }

    [Fact]
    public async Task parked_items_count_as_queued_work_for_drains()
    {
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 2, TimeProvider.System);
        using var gate = new SemaphoreSlim(1, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (var i = 0; i < 4; i++)
        {
            await scheduler.QueueAsync(_ => release.Task, JobPriority.Normal, AbortToken, AbortToken, gate);
        }

        // The permit holder leaves the queued count only after it becomes active (active rises first so a drain never
        // sees a false idle), so ActiveTasks == 1 can still read a total of 4. The total starts at 4 and only that
        // decrement lowers it before the release, so a total below 4 means the counts have settled and stay put.
        await Eventually.UntilAsync(
            () => scheduler.ParkedTasks == 3 && scheduler.TotalQueuedTasks < 4,
            _Timeout,
            cancellationToken: AbortToken
        );
        scheduler.TotalQueuedTasks.Should().Be(3);
        scheduler.GetDiagnostics().Should().NotContain("DISCREPANCY");
        (await scheduler.WaitForRunningTasksAsync(TimeSpan.FromMilliseconds(100), AbortToken)).Should().BeFalse();

        release.SetResult();
        (await scheduler.WaitForRunningTasksAsync(_Timeout, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task frozen_scheduler_still_runs_parked_items()
    {
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 2, TimeProvider.System);
        using var gate = new SemaphoreSlim(1, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = 0;

        for (var i = 0; i < 4; i++)
        {
            await scheduler.QueueAsync(
                async _ =>
                {
                    await release.Task.Bounded();
                    Interlocked.Increment(ref completed);
                },
                JobPriority.Normal,
                AbortToken,
                AbortToken,
                gate
            );
        }

        await Eventually.UntilAsync(() => scheduler.ParkedTasks == 3, _Timeout, cancellationToken: AbortToken);

        // The shutdown drain freezes the pool and then waits for admitted work, parked items included.
        scheduler.Freeze();
        release.SetResult();

        (await scheduler.WaitForRunningTasksAsync(_Timeout, AbortToken)).Should().BeTrue();
        completed.Should().Be(4);
    }

    [Fact]
    public async Task dispose_with_parked_items_completes()
    {
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 2, TimeProvider.System);
        using var gate = new SemaphoreSlim(1, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        for (var i = 0; i < 4; i++)
        {
            await scheduler.QueueAsync(
                async ct => await release.Task.WaitAsync(ct),
                JobPriority.Normal,
                AbortToken,
                AbortToken,
                gate
            );
        }

        await Eventually.UntilAsync(() => scheduler.ParkedTasks == 3, _Timeout, cancellationToken: AbortToken);

        var dispose = scheduler.DisposeAsync().AsTask();
        await dispose.Bounded(_Timeout);
    }

    [Fact]
    public async Task long_running_work_waits_for_its_function_gate()
    {
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 2, TimeProvider.System);
        using var gate = new SemaphoreSlim(1, 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var maxRunning = 0;
        var completed = 0;

        for (var i = 0; i < 3; i++)
        {
            await scheduler.QueueAsync(
                async _ =>
                {
                    var now = Interlocked.Increment(ref running);
                    _SetMax(ref maxRunning, now);
                    await release.Task.Bounded();
                    Interlocked.Decrement(ref running);
                    Interlocked.Increment(ref completed);
                },
                JobPriority.LongRunning,
                AbortToken,
                AbortToken,
                gate
            );
        }

        await Eventually.UntilAsync(() => Volatile.Read(ref running) == 1, _Timeout, cancellationToken: AbortToken);
        release.SetResult();
        await Eventually.UntilAsync(() => Volatile.Read(ref completed) == 3, _Timeout, cancellationToken: AbortToken);

        maxRunning.Should().Be(1);
    }

    [Fact]
    public async Task drain_after_cancel_executions_still_runs_accepted_work_and_completes_wait()
    {
        var workerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdInitialWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateCalls = 0;
        var restartedSawCancelled = false;

        await using var scheduler = new JobsTaskScheduler(
            maxConcurrency: 1,
            TimeProvider.System,
            workerStartGate: (_, ct) =>
            {
                if (Interlocked.Increment(ref gateCalls) == 1)
                {
                    workerEntered.TrySetResult();
                    return holdInitialWorker.Task.WaitAsync(ct);
                }

                if (ct.IsCancellationRequested)
                {
                    Volatile.Write(ref restartedSawCancelled, true);
                }

                return Task.CompletedTask;
            }
        );

        await workerEntered.Task.Bounded(_Timeout);

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await scheduler.QueueAsync(
            _ =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            },
            JobPriority.Normal,
            AbortToken
        );

        scheduler.BeginDrain();
        await scheduler.CancelExecutionsAsync();

        (await scheduler.WaitForRunningTasksAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();
        ran.Task.IsCompletedSuccessfully.Should().BeTrue();
        Volatile.Read(ref restartedSawCancelled).Should().BeFalse();
    }

    [Fact]
    public async Task begin_drain_runs_parked_items_without_releasing_unheld_gate_permits()
    {
        using var gate = new SemaphoreSlim(0, 1);

        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 2, TimeProvider.System);
        var ranCount = 0;

        for (var i = 0; i < 3; i++)
        {
            await scheduler.QueueAsync(
                _ =>
                {
                    Interlocked.Increment(ref ranCount);
                    return Task.CompletedTask;
                },
                JobPriority.Normal,
                AbortToken,
                AbortToken,
                gate
            );
        }

        await Eventually.UntilAsync(() => scheduler.ParkedTasks == 3, _Timeout, cancellationToken: AbortToken);

        scheduler.BeginDrain();

        (await scheduler.WaitForRunningTasksAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();
        Volatile.Read(ref ranCount).Should().Be(3);
        scheduler.ParkedTasks.Should().Be(0);
        gate.CurrentCount.Should().Be(0, "drained items never acquired a permit and must not release one");
        gate.Release();
        gate.CurrentCount.Should().Be(1);
    }

    [Fact]
    public async Task resume_does_not_send_an_item_of_the_ended_drain_back_behind_its_gate()
    {
        // The only worker is busy, so the gated item is still queued when the drain begins and when it ends.
        using var gate = new SemaphoreSlim(0, 1);
        await using var scheduler = new JobsTaskScheduler(maxConcurrency: 1, TimeProvider.System);
        var workerBusy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var freeWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await scheduler.QueueAsync(
            async _ =>
            {
                workerBusy.TrySetResult();
                await freeWorker.Task.Bounded();
            },
            JobPriority.Normal,
            AbortToken
        );
        await workerBusy.Task.Bounded(_Timeout);

        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await scheduler.QueueAsync(
            _ =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            },
            JobPriority.Normal,
            AbortToken,
            AbortToken,
            gate
        );

        scheduler.BeginDrain();
        scheduler.Resume();
        freeWorker.TrySetResult();

        await ran.Task.Bounded(_Timeout);
        gate.CurrentCount.Should().Be(0, "the item only hands its row back, so it neither takes nor returns a permit");
        scheduler.ParkedTasks.Should().Be(0);
    }

    [Fact]
    public async Task idle_worker_retirement_ignores_backward_wall_clock_jumps()
    {
        var clock = new WallClockJumpableFakeTimeProvider(new DateTimeOffset(2026, 7, 24, 10, 0, 0, TimeSpan.Zero));
        await using var scheduler = new JobsTaskScheduler(
            maxConcurrency: 2,
            clock,
            idleWorkerTimeout: TimeSpan.FromSeconds(10)
        );
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        for (var i = 0; i < 2; i++)
        {
            await scheduler.QueueAsync(
                async _ =>
                {
                    Interlocked.Increment(ref started);
                    await release.Task.Bounded();
                },
                JobPriority.Normal,
                AbortToken
            );
        }

        await Eventually.UntilAsync(() => Volatile.Read(ref started) == 2, _Timeout, cancellationToken: AbortToken);
        scheduler.ActiveWorkers.Should().Be(2);

        clock.JumpWallClock(TimeSpan.FromHours(-2));
        release.SetResult();
        (await scheduler.WaitForRunningTasksAsync(_Timeout, AbortToken)).Should().BeTrue();

        // Advance monotonic time in bounded steps well below the 2-hour wall-clock jump so a worker that arms its
        // idle timer after the first advance is still woken deterministically.
        var advances = 0;
        await Eventually.UntilAsync(
            () =>
            {
                if (scheduler.ActiveWorkers == 1)
                {
                    return true;
                }

                if (advances < 10)
                {
                    advances++;
                    clock.Advance(TimeSpan.FromSeconds(11));
                }

                return scheduler.ActiveWorkers == 1;
            },
            _Timeout,
            cancellationToken: AbortToken
        );
    }

    private static void _SetMax(ref int target, int value)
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

    private async Task _RunAsync(JobsTaskScheduler scheduler, SemaphoreSlim? gate)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await scheduler.QueueAsync(
            _ =>
            {
                done.TrySetResult();
                return Task.CompletedTask;
            },
            JobPriority.Normal,
            AbortToken,
            AbortToken,
            gate
        );

        await done.Task.Bounded();
    }

    private static async Task<long> _WaitUntilParkedAsync(
        JobsTaskScheduler scheduler,
        CountingTimeProvider timeProvider
    )
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        budget.CancelAfter(_Timeout);
        var previous = -1L;

        while (true)
        {
            var current = timeProvider.TimerCount;

            if (current == previous && current >= scheduler.ActiveWorkers)
            {
                return current;
            }

            previous = current;
            // real-wait: settles until the timer count holds steady across a poll; a stable count raises no signal
            await Task.Delay(TimeSpan.FromMilliseconds(100), budget.Token);
        }
    }

    // create-timer: counts timers on the real clock, because an idle pool must arm none while real time passes
    private sealed class CountingTimeProvider : TimeProvider
    {
        private long _timerCount;

        public long TimerCount => Interlocked.Read(ref _timerCount);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _timerCount);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }
}
