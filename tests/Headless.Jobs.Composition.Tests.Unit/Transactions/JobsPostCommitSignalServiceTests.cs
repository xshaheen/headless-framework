// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using System.Runtime.ExceptionServices;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Infrastructure;
using Headless.Jobs.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tests.Instrumentation;

namespace Tests.Transactions;

/// <summary>
/// The hosted worker that drains coordinated post-commit signals: bounded per-signal processing, log-and-continue,
/// drop-on-full, and the shutdown drain. The manager-side callback shape is covered by
/// <see cref="JobsManagerCoordinatedRoutingTests" />.
/// </summary>
// The drop counter is read from the process-wide Jobs meter, so a host another test stops in parallel would add its
// own drops to these measurements.
[Collection<JobsInstrumentationCollection>]
public sealed class JobsPostCommitSignalServiceTests : TestBase
{
    // Every wait on worker progress is bounded so a regression fails the test instead of hanging the run.
    private static readonly TimeSpan _WaitTimeout = TimeSpan.FromSeconds(30);

    // Short enough that a test waits on the real bound rather than the 30-second default.
    private static readonly TimeSpan _ShortDeadline = TimeSpan.FromMilliseconds(50);
    private readonly List<JobsPostCommitSignalService> _services = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var service in _services)
        {
            await service.StopAsync(AbortToken);
            service.Dispose();
        }

        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_read_the_clock_when_the_signal_is_processed_not_when_it_was_enqueued()
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 9, 13, 12, 0, 0, TimeSpan.Zero));
        var (service, _) = _CreateService(timeProvider);
        var observed = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        service
            .TrySignal(new TestPostCommitSignal("clock", (now, _) =>
                {
                    observed.TrySetResult(now);
                    return Task.CompletedTask;
                }))
            .Should()
            .BeTrue();

        // The commit happened five seconds after the enqueue; the worker must see the later instant.
        timeProvider.Advance(TimeSpan.FromSeconds(5));
        await service.StartAsync(AbortToken);

        (await observed.Task.WaitAsync(_WaitTimeout, AbortToken)).Should().Be(timeProvider.GetUtcNow());
    }

    [Fact]
    public async Task should_log_a_faulting_signal_and_process_the_next_one()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider());
        var boom = new InvalidOperationException("side effect boom");
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.TrySignal(new TestPostCommitSignal("first", (_, _) => Task.FromException(boom)));
        service.TrySignal(new TestPostCommitSignal("second", (_, _) =>
            {
                second.TrySetResult();
                return Task.CompletedTask;
            }));

        await service.StartAsync(AbortToken);

        await second.Task.WaitAsync(_WaitTimeout, AbortToken);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && ReferenceEquals(e.Exception, boom));
    }

    [Fact]
    public async Task should_abandon_a_signal_that_ignores_cancellation_after_the_deadline_and_process_the_next_one()
    {
        // The registered clock is frozen: the bound waits real time, so a test host's clock that nobody advances
        // cannot keep the worker on a hung send.
        var (service, logger) = _CreateService(new FakeTimeProvider(), _ShortDeadline);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.TrySignal(new TestPostCommitSignal("hung", (_, _) =>
            {
                started.TrySetResult();
                return neverCompletes.Task;
            }));
        service.TrySignal(new TestPostCommitSignal("second", (_, _) =>
            {
                second.TrySetResult();
                return Task.CompletedTask;
            }));

        await service.StartAsync(AbortToken);
        await started.Task.WaitAsync(_WaitTimeout, AbortToken);
        await second.Task.WaitAsync(_WaitTimeout, AbortToken);

        neverCompletes.Task.IsCompleted.Should().BeFalse();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Exception == null);

        // Release the abandoned task; the worker never retained it.
        neverCompletes.SetResult();
    }

    [Fact]
    public async Task should_log_a_late_fault_from_an_abandoned_signal()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider(), _ShortDeadline);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateFault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.TrySignal(new TestPostCommitSignal("late", (_, _) =>
            {
                started.TrySetResult();
                return lateFault.Task;
            }));

        await service.StartAsync(AbortToken);
        await started.Task.WaitAsync(_WaitTimeout, AbortToken);
        await logger.WaitForAsync(e => e.Level == LogLevel.Warning && e.Exception == null, AbortToken);

        var boom = new InvalidOperationException("late boom");
        lateFault.SetException(boom);

        var entry = await logger.WaitForAsync(e => e.Exception is not null, AbortToken);
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Exception.Should().BeOfType<AggregateException>().Which.InnerExceptions.Should().Contain(boom);
    }

    [Fact]
    public void should_drop_the_incoming_signal_with_a_warning_and_a_counter_when_the_channel_is_full()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider());
        using var drops = new DroppedSignalCounter();

        for (var i = 0; i < JobsPostCommitSignalService.Capacity; i++)
        {
            service.TrySignal(TestPostCommitSignal.NoOp()).Should().BeTrue();
        }

        service.TrySignal(TestPostCommitSignal.NoOp("overflow")).Should().BeFalse();

        service.PendingCount.Should().Be(JobsPostCommitSignalService.Capacity);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Exception == null);
        drops.Measurements.Should().ContainSingle().Which.Should().Be((1L, "full"));
    }

    [Fact]
    public async Task should_drain_signals_already_present_on_stop_and_reject_new_ones()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider());
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondProcessed = false;
        var thirdProcessed = false;
        await service.StartAsync(AbortToken);
        service.TrySignal(new TestPostCommitSignal("first", (_, _) =>
            {
                firstStarted.TrySetResult();
                return releaseFirst.Task;
            }));
        await firstStarted.Task.WaitAsync(_WaitTimeout, AbortToken);
        service
            .TrySignal(new TestPostCommitSignal("second", (_, _) =>
                {
                    secondProcessed = true;
                    return Task.CompletedTask;
                }))
            .Should()
            .BeTrue();

        var stop = service.StopAsync(AbortToken);

        service
            .TrySignal(new TestPostCommitSignal("third", (_, _) =>
                {
                    thirdProcessed = true;
                    return Task.CompletedTask;
                }))
            .Should()
            .BeFalse();
        releaseFirst.SetResult();
        await stop.WaitAsync(_WaitTimeout, AbortToken);

        secondProcessed.Should().BeTrue();
        thirdProcessed.Should().BeFalse();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Exception == null);
    }

    [Fact]
    public async Task should_process_or_report_a_signal_accepted_while_idle_when_stop_follows_without_yielding()
    {
        // Two races share this shape. base.StartAsync runs the loop through Task.Run bound to the stopping token,
        // so a stop before the pool picks the worker up cancels it without the loop ever reading; and once the
        // loop runs, a stop that cancelled a token observed by its idle wait would skip an item queued between the
        // inner loop running dry and the next wait (two adjacent statements on the worker thread, so that exact
        // window cannot be pinned from a test). Either way TrySignal already reported the signal accepted, so it
        // must run or be reported as dropped; it must never vanish.
        var (service, logger) = _CreateService(new FakeTimeProvider());
        using var drops = new DroppedSignalCounter();
        var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await service.StartAsync(AbortToken);

        service
            .TrySignal(new TestPostCommitSignal("idle", (_, _) =>
                {
                    processed.TrySetResult();
                    return Task.CompletedTask;
                }))
            .Should()
            .BeTrue();
        var stop = service.StopAsync(AbortToken);

        await stop.WaitAsync(_WaitTimeout, AbortToken);
        service.PendingCount.Should().Be(0);

        if (processed.Task.IsCompleted)
        {
            logger.Entries.Should().BeEmpty();
            drops.Measurements.Should().BeEmpty();
        }
        else
        {
            logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Exception == null);
            drops.Measurements.Should().ContainSingle().Which.Should().Be((1L, "stopping"));
        }
    }

    [Fact]
    public async Task should_report_a_signal_still_queued_when_stopped_before_activation()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider(), barrier: new JobsActivationBarrier());
        using var drops = new DroppedSignalCounter();
        var processed = false;
        await service.StartAsync(AbortToken);
        service
            .TrySignal(new TestPostCommitSignal("queued", (_, _) =>
                {
                    processed = true;
                    return Task.CompletedTask;
                }))
            .Should()
            .BeTrue();

        await service.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);

        processed.Should().BeFalse();
        service.PendingCount.Should().Be(0);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Exception == null);
        drops.Measurements.Should().ContainSingle().Which.Should().Be((1L, "stopping"));
    }

    [Fact]
    public async Task should_abandon_the_drain_when_the_shutdown_budget_is_exhausted()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider());
        using var drops = new DroppedSignalCounter();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondProcessed = false;
        await service.StartAsync(AbortToken);
        service.TrySignal(new TestPostCommitSignal("first", async (_, cancellationToken) =>
            {
                firstStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    firstCancelled.TrySetResult();
                    throw;
                }
            }));
        await firstStarted.Task.WaitAsync(_WaitTimeout, AbortToken);
        service.TrySignal(new TestPostCommitSignal("second", (_, _) =>
            {
                secondProcessed = true;
                return Task.CompletedTask;
            }));
        using var shutdownBudget = new CancellationTokenSource();

        var stop = service.StopAsync(shutdownBudget.Token);
        await shutdownBudget.CancelAsync();

        await stop.WaitAsync(_WaitTimeout, AbortToken);
        await firstCancelled.Task.WaitAsync(_WaitTimeout, AbortToken);
        await service.ExecuteTask!.WaitAsync(_WaitTimeout, AbortToken);
        secondProcessed.Should().BeFalse();
        service.PendingCount.Should().Be(0);
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Exception == null);
        drops.Measurements.Should().ContainSingle().Which.Should().Be((1L, "stopping"));
    }

    [Fact]
    public async Task should_log_a_late_fault_from_a_signal_abandoned_by_shutdown_budget_exhaustion()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateFault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await service.StartAsync(AbortToken);
        // The side effect ignores the drain token; it faults only after the budget cancellation abandoned it.
        service.TrySignal(new TestPostCommitSignal("late", (_, _) =>
            {
                started.TrySetResult();
                return lateFault.Task;
            }));
        await started.Task.WaitAsync(_WaitTimeout, AbortToken);
        using var shutdownBudget = new CancellationTokenSource();

        var stop = service.StopAsync(shutdownBudget.Token);
        await shutdownBudget.CancelAsync();
        await stop.WaitAsync(_WaitTimeout, AbortToken);
        // The stop can return before the worker parks in its wait on the side effect. Faulting it before then makes
        // that wait rethrow the fault directly instead of observing the cancellation, so wait for the worker to log
        // the abandon (its only Debug entry) first.
        await logger.WaitForAsync(e => e.Level == LogLevel.Debug && e.Exception is null, AbortToken);

        var boom = new InvalidOperationException("late boom after shutdown");
        lateFault.SetException(boom);

        var entry = await logger.WaitForAsync(e => e.Exception is not null, AbortToken);
        entry.Level.Should().Be(LogLevel.Warning);
        entry.Exception.Should().BeOfType<AggregateException>().Which.InnerExceptions.Should().Contain(boom);
    }

    [Fact]
    public async Task should_stay_closed_when_activation_failed()
    {
        var barrier = new JobsActivationBarrier();
        barrier.MarkFailed(new InvalidOperationException("activation failed"));
        var (service, logger) = _CreateService(new FakeTimeProvider(), barrier: barrier);
        using var drops = new DroppedSignalCounter();
        var processed = false;

        await service.StartAsync(AbortToken);
        await service.ExecuteTask!.WaitAsync(_WaitTimeout, AbortToken);
        service
            .TrySignal(new TestPostCommitSignal("late", (_, _) =>
                {
                    processed = true;
                    return Task.CompletedTask;
                }))
            .Should()
            .BeFalse();

        // The exited loop closed the writer, so the late signal is reported as a stopping drop, not accepted.
        processed.Should().BeFalse();
        drops.Measurements.Should().ContainSingle().Which.Should().Be((1L, "stopping"));
        logger
            .Entries.Should()
            .ContainSingle(e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task should_exit_when_stopped_before_activation()
    {
        var (service, _) = _CreateService(new FakeTimeProvider(), barrier: new JobsActivationBarrier());

        await service.StartAsync(AbortToken);
        await service.StopAsync(AbortToken);

        service.ExecuteTask!.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_share_one_pass_between_waiting_neighbors_and_still_run_each_in_order()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider());
        var log = new SharedPassLog();
        var startedJob = Guid.NewGuid();
        log.OnPass = (_, started, _) =>
        {
            started(startedJob);
            return Task.CompletedTask;
        };

        // "other" cannot share a pass, so nothing behind it may join the pass in front of it, and nothing overtakes it.
        service.TrySignal(log.Signal("a"));
        service.TrySignal(log.Signal("b"));
        service.TrySignal(log.Plain("other"));
        service.TrySignal(log.Signal("c"));
        service.TrySignal(log.Signal("d"));
        service.TrySignal(log.Plain("last"));

        await service.StartAsync(AbortToken);
        await service.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);

        log.Passes.Select(pass => string.Join(',', pass)).Should().Equal("a,b", "c,d");
        log.Runs.Select(run => run.Scope).Should().Equal("a", "b", "other", "c", "d", "last");
        log.Runs.Where(run => run.IsShared)
            .Should()
            .OnlyContain(run => run.StartedTogether != null && run.StartedTogether.Single() == startedJob);
        logger.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task should_run_a_lone_signal_without_a_shared_pass()
    {
        var (service, _) = _CreateService(new FakeTimeProvider());
        var log = new SharedPassLog();
        service.TrySignal(log.Signal("alone"));

        await service.StartAsync(AbortToken);
        await service.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);

        log.Passes.Should().BeEmpty();
        log.Runs.Should().ContainSingle().Which.StartedTogether.Should().BeNull();
    }

    [Fact]
    public async Task should_cap_a_shared_pass_by_rows_not_by_signals()
    {
        const int max = JobsPostCommitSignalService.MaxSharedRows;
        var (service, _) = _CreateService(new FakeTimeProvider());
        var log = new SharedPassLog();
        service.TrySignal(log.Signal("most", max - 1));
        service.TrySignal(log.Signal("fills", 1));
        service.TrySignal(log.Signal("oversized", max + 1));
        service.TrySignal(log.Signal("next", 1));

        await service.StartAsync(AbortToken);
        await service.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);

        log.Passes.Select(pass => string.Join(',', pass)).Should().Equal("most,fills");
        log.Runs.Select(run => run.Scope).Should().Equal("most", "fills", "oversized", "next");
        // The claim limits one batch to this many rows; a larger pass would be split by the store anyway.
        max.Should().BeLessThanOrEqualTo(JobsClaimStrategyDefaults.MaxClaimBatchSize);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_run_every_signal_on_its_own_after_its_shared_pass_failed(bool hangs)
    {
        // The hung pass ignores its cancellation, like a driver stuck on a dead connection.
        var (service, logger) = _CreateService(new FakeTimeProvider(), sharedPassDeadline: _ShortDeadline);
        var log = new SharedPassLog();
        var boom = new InvalidOperationException("pass boom");
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var passToken = CancellationToken.None;
        log.OnPass = (_, _, cancellationToken) =>
        {
            passToken = cancellationToken;
            return hangs ? neverCompletes.Task : Task.FromException(boom);
        };
        service.TrySignal(log.Signal("a"));
        service.TrySignal(log.Signal("b"));

        await service.StartAsync(AbortToken);
        await service.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);

        log.Runs.Select(run => run.Scope).Should().Equal("a", "b");
        log.Runs.Should().OnlyContain(run => run.StartedTogether == null);
        passToken.IsCancellationRequested.Should().Be(hangs);
        var entry = logger.Entries.Should().ContainSingle().Which;
        entry.Level.Should().Be(LogLevel.Warning);
        if (!hangs)
        {
            entry.Exception.Should().BeSameAs(boom);
        }

        neverCompletes.TrySetResult();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_the_jobs_a_shared_pass_started_before_it_was_cut_short(bool hangs)
    {
        // Without them a signal claims its running job again, or claims it twice while it still waits in the pool.
        var (service, logger) = _CreateService(new FakeTimeProvider(), sharedPassDeadline: _ShortDeadline);
        var log = new SharedPassLog();
        var startedJob = Guid.NewGuid();
        var lateJob = Guid.NewGuid();
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<Guid>? report = null;
        log.OnPass = (_, started, _) =>
        {
            report = started;
            started(startedJob);
            return hangs ? neverCompletes.Task : Task.FromException(new InvalidOperationException("pass boom"));
        };
        service.TrySignal(log.Signal("a"));
        service.TrySignal(log.Signal("b"));

        await service.StartAsync(AbortToken);
        await service.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);
        report!(lateJob);

        log.Runs.Select(run => run.Scope).Should().Equal("a", "b");
        log.Runs.Should().OnlyContain(run => run.StartedTogether != null && run.StartedTogether.Single() == startedJob);
        logger.Entries.Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        neverCompletes.TrySetResult();
    }

    [Fact]
    public async Task should_log_a_shared_pass_that_faults_between_the_end_of_the_wait_and_its_handling()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider(), sharedPassDeadline: _ShortDeadline);
        var log = new SharedPassLog();
        var boom = new InvalidOperationException("late pass boom");
        var pass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerThread = 0;
        log.OnPass = (_, _, cancellationToken) =>
        {
            // Returns once the bound has passed, so the worker's wait for the unfinished pass throws on this thread.
            cancellationToken.WaitHandle.WaitOne(_WaitTimeout).Should().BeTrue();
            Volatile.Write(ref workerThread, Environment.CurrentManagedThreadId);
            return pass.Task;
        };
        service.TrySignal(log.Signal("a"));
        service.TrySignal(log.Signal("b"));

        // Runs on the throwing thread before any handler does, which is exactly the gap under test.
        AppDomain.CurrentDomain.FirstChanceException += faultPass;

        try
        {
            await service.StartAsync(AbortToken);
            await service.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= faultPass;
        }

        pass.Task.IsFaulted.Should().BeTrue("the pass must have faulted inside the gap");
        logger
            .Entries.Should()
            .ContainSingle(entry => entry.Exception is AggregateException)
            .Which.Exception.As<AggregateException>()
            .InnerExceptions.Should()
            .Equal(boom);
        log.Runs.Select(run => run.Scope).Should().Equal("a", "b");

        void faultPass(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (
                args.Exception is OperationCanceledException
                && Environment.CurrentManagedThreadId == Volatile.Read(ref workerThread)
            )
            {
                pass.TrySetException(boom);
            }
        }
    }

    [Fact]
    public async Task should_report_every_signal_of_a_shared_pass_that_shutdown_abandoned()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider());
        using var drops = new DroppedSignalCounter();
        var log = new SharedPassLog();
        var passStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log.OnPass = async (_, _, cancellationToken) =>
        {
            passStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        };
        service.TrySignal(log.Signal("a"));
        service.TrySignal(log.Signal("b"));
        service.TrySignal(log.Signal("c"));
        await service.StartAsync(AbortToken);
        await passStarted.Task.WaitAsync(_WaitTimeout, AbortToken);
        using var shutdownBudget = new CancellationTokenSource();

        var stop = service.StopAsync(shutdownBudget.Token);
        await shutdownBudget.CancelAsync();
        await stop.WaitAsync(_WaitTimeout, AbortToken);
        await service.ExecuteTask!.WaitAsync(_WaitTimeout, AbortToken);

        log.Runs.Should().BeEmpty();
        drops.Measurements.Should().Equal((1L, "stopping"), (1L, "stopping"), (1L, "stopping"));
        logger.Entries.Should().HaveCount(3).And.OnlyContain(e => e.Level == LogLevel.Warning && e.Exception == null);
    }

    [Fact]
    public async Task should_reject_signals_as_stopping_after_dispose_without_stop()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider());
        using var drops = new DroppedSignalCounter();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.TrySignal(new TestPostCommitSignal("first", (_, _) =>
            {
                started.TrySetResult();
                return Task.CompletedTask;
            }));

        await service.StartAsync(AbortToken);
        await started.Task.WaitAsync(_WaitTimeout, AbortToken);

        // Dispose without StopAsync: later TrySignal must fail with reason "stopping", never buffer into a dead channel.
        service.Dispose();
        await service.ExecuteTask!.WaitAsync(_WaitTimeout, AbortToken);

        var accepted = service.TrySignal(new TestPostCommitSignal("after-dispose", (_, _) => Task.CompletedTask));

        accepted.Should().BeFalse();
        drops.Measurements.Should().Contain((1L, "stopping"));
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Exception == null);
    }

    [Fact]
    public async Task should_observe_late_fault_when_signal_faults_between_timeout_and_catch()
    {
        var (service, logger) = _CreateService(new FakeTimeProvider(), signalDeadline: _ShortDeadline);
        var boom = new InvalidOperationException("late signal boom");
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerThread = 0;

        service.TrySignal(new TestPostCommitSignal("timed-out-then-faulted", (_, _) =>
            {
                Volatile.Write(ref workerThread, Environment.CurrentManagedThreadId);
                return work.Task;
            }));

        AppDomain.CurrentDomain.FirstChanceException += faultWork;

        try
        {
            await service.StartAsync(AbortToken);
            await service.StopAsync(AbortToken).WaitAsync(_WaitTimeout, AbortToken);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= faultWork;
        }

        work.Task.IsFaulted.Should().BeTrue("the signal must have faulted inside the gap");
        logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Warning && entry.Exception == null);
        logger
            .Entries.Should()
            .ContainSingle(entry => entry.Exception is AggregateException)
            .Which.Exception.As<AggregateException>()
            .InnerExceptions.Should()
            .Equal(boom);

        void faultWork(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (args.Exception is TimeoutException && Volatile.Read(ref workerThread) != 0)
            {
                work.TrySetException(boom);
            }
        }
    }

    private (JobsPostCommitSignalService Service, CapturingLogger<JobsPostCommitSignalService> Logger) _CreateService(
        TimeProvider timeProvider,
        TimeSpan? signalDeadline = null,
        JobsActivationBarrier? barrier = null,
        TimeSpan? sharedPassDeadline = null
    )
    {
        var logger = new CapturingLogger<JobsPostCommitSignalService>();
        var service = new JobsPostCommitSignalService(barrier ?? TestActivationBarrier.Opened(), timeProvider, logger)
        {
            SignalDeadline = signalDeadline ?? JobsPostCommitSignalService.DefaultSignalDeadline,
            SharedPassDeadline = sharedPassDeadline ?? JobsPostCommitSignalService.DefaultSharedPassDeadline,
        };
        _services.Add(service);

        return (service, logger);
    }

    // What the worker's single loop did, in order. Read it only after the worker stopped.
    private sealed class SharedPassLog
    {
        public Func<IReadOnlyList<string>, Action<Guid>, CancellationToken, Task> OnPass { get; set; } =
            (_, _, _) => Task.CompletedTask;

        public List<IReadOnlyList<string>> Passes { get; } = [];

        public List<(string Scope, bool IsShared, IReadOnlySet<Guid>? StartedTogether)> Runs { get; } = [];

        public SharedTestPostCommitSignal Signal(string scope, int rows = 1)
        {
            return new(
                scope,
                rows,
                (scopes, started, cancellationToken) =>
                {
                    Passes.Add(scopes);
                    return OnPass(scopes, started, cancellationToken);
                },
                (signal, _) =>
                {
                    Runs.Add((scope, IsShared: true, signal.StartedTogether));
                    return Task.CompletedTask;
                }
            );
        }

        public TestPostCommitSignal Plain(string scope)
        {
            return new(scope, (_, _) =>
            {
                Runs.Add((scope, IsShared: false, StartedTogether: null));
                return Task.CompletedTask;
            });
        }
    }

    private sealed class DroppedSignalCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly Lock _gate = new();

        public List<(long Value, string Reason)> Measurements { get; } = [];

        public DroppedSignalCounter()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (
                    string.Equals(instrument.Meter.Name, JobsDiagnostics.SourceName, StringComparison.Ordinal)
                    && string.Equals(
                        instrument.Name,
                        JobsMetrics.PostCommitSignalsDroppedName,
                        StringComparison.Ordinal
                    )
                )
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>(
                (_, measurement, tags, _) =>
                {
                    var reason = "";

                    foreach (var tag in tags)
                    {
                        if (string.Equals(tag.Key, JobsMetrics.TagDropReason, StringComparison.Ordinal))
                        {
                            reason = tag.Value?.ToString() ?? "";
                        }
                    }

                    lock (_gate)
                    {
                        Measurements.Add((measurement, reason));
                    }
                }
            );
            _listener.Start();
        }

        public void Dispose()
        {
            _listener.Dispose();
        }
    }
}
