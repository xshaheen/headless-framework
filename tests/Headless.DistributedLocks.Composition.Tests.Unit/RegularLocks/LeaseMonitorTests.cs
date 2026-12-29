// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Tests.Fakes;

namespace Tests.RegularLocks;

public sealed class LeaseMonitorTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();

    [Fact]
    public async Task should_cancel_handle_lost_token_when_handle_returns_lost()
    {
        // given
        var handle = new FakeLeaseHandle(_timeProvider);
        handle.Enqueue(LeaseMonitor.LeaseState.Lost);
        await using var sut = _CreateMonitor(handle);

        // when
        sut.TriggerImmediateValidation();
        await _WaitForLossAsync(sut);

        // then
        sut.LostToken.IsCancellationRequested.Should().BeTrue();
        handle.InvocationCount.Should().Be(1);
    }

    [Fact]
    public async Task should_not_cancel_when_unknown_is_followed_by_renewed_before_lease_duration()
    {
        // given
        var handle = new FakeLeaseHandle(_timeProvider);
        handle.Enqueue(new TimeoutException("transient"));
        handle.Enqueue(LeaseMonitor.LeaseState.Renewed);
        await using var sut = _CreateMonitor(handle);

        // when - Unknown then Renewed within budget — must NOT cancel. A real handle reports the renew it sent at 3s,
        // which moves the deadline from 9s to 3s + 10s - 1s = 12s.
        sut.TriggerImmediateValidation();
        await handle.WhenInvokedAsync(1).Bounded();
        _timeProvider.Advance(TimeSpan.FromSeconds(3));
        sut.OnLeaseRenewed(_timeProvider.GetTimestamp(), handle.LeaseDuration);
        sut.TriggerImmediateValidation();
        await handle.WhenInvokedAsync(2).Bounded();
        _timeProvider.Advance(TimeSpan.FromSeconds(6));
        sut.TriggerImmediateValidation();
        // The advance also fires the cadence wait armed at 3s, so the cadence and the nudge can each run a probe and
        // the count can pass 3 before it is read.
        await handle.WhenInvokedAsync(3).Bounded();

        // then - still alive after Unknown → Renewed.
        sut.LostToken.IsCancellationRequested.Should().BeFalse();

        // and - convert the negative assertion into a positive observation: enqueue Lost and
        // confirm the monitor DOES react when storage subsequently confirms loss.
        handle.Enqueue(LeaseMonitor.LeaseState.Lost);
        sut.TriggerImmediateValidation();
        await _WaitForLossAsync(sut);
    }

    [Fact]
    public async Task should_self_mark_lost_when_unknown_lifetime_reaches_lease_duration()
    {
        // given - a cadence as long as the lease, because one advance fires its timers in due order: a shorter cadence
        // would wake the loop first, which could then probe again before the deadline declares the loss
        var lease = TimeSpan.FromSeconds(10);
        var handle = new FakeLeaseHandle(_timeProvider) { LeaseDuration = lease, MonitoringCadence = lease };
        handle.Enqueue(new TimeoutException("transient"));
        await using var sut = _CreateMonitor(handle);
        var lostSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var lostRegistration = sut.LostToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            lostSignal
        );

        // when
        sut.TriggerImmediateValidation();
        await handle.WhenInvokedAsync(1).Bounded();
        _timeProvider.Advance(handle.LeaseDuration);
        sut.TriggerImmediateValidation();
        await lostSignal.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then
        sut.LostToken.IsCancellationRequested.Should().BeTrue();
        handle.InvocationCount.Should().Be(1);
    }

    [Fact]
    public async Task should_validate_constructor_cadence_is_not_longer_than_lease()
    {
        // given
        var handle = new FakeLeaseHandle(_timeProvider)
        {
            LeaseDuration = TimeSpan.FromSeconds(5),
            MonitoringCadence = TimeSpan.FromSeconds(6),
        };

        // when
        var act = () => _CreateMonitor(handle);

        // then
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void should_throw_argument_null_exception_on_constructor_null_parameters(
        bool nullHandle,
        bool nullTimeProvider,
        bool nullLogger
    )
    {
        var handle = nullHandle ? null : new FakeLeaseHandle(_timeProvider);
        var timeProvider = nullTimeProvider ? null : _timeProvider;
        var logger = nullLogger ? null : LoggerFactory.CreateLogger(nameof(LeaseMonitor));
        var act = () => new LeaseMonitor(handle!, timeProvider!, logger!);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task should_mark_lost_at_deadline_when_polling_keeps_returning_held()
    {
        // given - polling mode where storage confirms ownership on every probe. Held proves the key still exists
        // but does not extend it, so the store still expires the 10s lease at 10s. The deadline is
        // 10s - min(10% of 10s, 5s) = 9s.
        var handle = new FakeLeaseHandle(_timeProvider);
        await using var sut = _CreateMonitor(handle);

        // when - Held probes at 0s, 3s, 6s and just short of 9s
        await _RunIterationAndWait(sut, handle, expectedCount: 1);
        _timeProvider.Advance(TimeSpan.FromSeconds(3));
        await _RunIterationAndWait(sut, handle, expectedCount: 2);
        _timeProvider.Advance(TimeSpan.FromSeconds(3));
        await _RunIterationAndWait(sut, handle, expectedCount: 3);
        _timeProvider.Advance(TimeSpan.FromSeconds(3) - TimeSpan.FromMilliseconds(1));
        await _RunIterationAndWait(sut, handle, expectedCount: 4);

        // then
        sut.LostToken.IsCancellationRequested.Should().BeFalse();

        // when - the deadline, with the last probe still Held
        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));
        await _WaitForLossAsync(sut);

        // then - the deadline declared loss, not a probe
        handle.InvocationCount.Should().Be(4);
    }

    [Fact]
    public async Task should_signal_handle_lost_when_monitor_loop_faults()
    {
        // given - a logger that throws on Log calls. The first state transition logs via
        // LogLeaseMonitorStateChanged; the throw escapes _SetState → _RunIterationAsync →
        // _MonitoringLoopAsync, faulting MonitoringTask. The OnlyOnFaulted continuation MUST
        // cancel LostToken as a fail-safe.
        var handle = new FakeLeaseHandle(_timeProvider);
        handle.Enqueue(LeaseMonitor.LeaseState.Renewed);
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        logger
            .When(l =>
                l.Log(
                    Arg.Any<LogLevel>(),
                    Arg.Any<EventId>(),
                    Arg.Any<object>(),
                    Arg.Any<Exception?>(),
                    Arg.Any<Func<object, Exception?, string>>()
                )
            )
            .Do(_ => throw new InvalidOperationException("logger boom"));
        await using var sut = new LeaseMonitor(handle, _timeProvider, logger);

        // when
        sut.TriggerImmediateValidation();
        await _WaitForLossAsync(sut);

        // then
        sut.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_dispose_idempotently()
    {
        // given
        await using var sut = _CreateMonitor(new FakeLeaseHandle(_timeProvider));

        // when
        await sut.DisposeAsync();
        await sut.DisposeAsync();

        // then
        sut.MonitoringTask.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_exit_monitoring_loop_when_only_reference_is_garbage_collected()
    {
        // AC6 — GC abandonment. If a consumer drops the monitor without disposing it, the
        // loop must observe a dead WeakReference<LeaseMonitor> on its next cadence iteration
        // and exit. The OnlyOnFaulted continuation MUST NOT capture `this` (otherwise it would
        // strong-root the monitor for the lifetime of MonitoringTask, defeating this invariant).
        // The lease is long enough that the loss deadline cannot end the loop inside the test's advances, so only
        // the dead weak reference can.
        var timeProvider = new TimerSignalingFakeTimeProvider();
        var cadence = TimeSpan.FromSeconds(1);
        var handle = new FakeLeaseHandle(timeProvider)
        {
            LeaseDuration = TimeSpan.FromHours(1),
            MonitoringCadence = cadence,
        };
        var monitoringTask = _CreateMonitorAndDropReference(handle, timeProvider);

        // when - drive GC + a cadence advance repeatedly until the loop observes the dead
        // WeakReference and exits. GC need not reclaim an object parked behind an in-flight async continuation on the
        // first collection, so a single pass is not enough. Each advance happens only once the loop has armed its
        // cadence wait (FakeTimeProvider.Advance fires only timers already registered), and the loop then either
        // re-arms it (the monitor is still reachable) or exits (it is not), so each pass waits for exactly one of the
        // two instead of sleeping. In production real time always advances.
        await timeProvider.WhenTimerCreated(cadence).Bounded();

        for (var attempt = 0; attempt < 50 && !monitoringTask.IsCompleted; attempt++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);

            var rearmed = timeProvider.WatchForTimer(cadence);
            timeProvider.Advance(TimeSpan.FromSeconds(2));

            _ = await Task.WhenAny(monitoringTask, rearmed).Bounded();
        }

        // then
        monitoringTask.IsCompleted.Should().BeTrue();
    }

    private Task _CreateMonitorAndDropReference(FakeLeaseHandle handle, TimeProvider timeProvider)
    {
        // Helper isolates the strong-reference scope so the JIT cannot keep the LeaseMonitor
        // alive in a local on the caller's stack frame across GC.Collect.
        // CA2000: intentionally not disposed — this test verifies GC reclaims an abandoned monitor.
        var monitor = new LeaseMonitor(handle, timeProvider, LoggerFactory.CreateLogger(nameof(LeaseMonitor)));
        var task = monitor.MonitoringTask;
        monitor = null;
        _ = monitor; // suppress "unused" — intent is to overwrite the local.
        return task;
    }

    [Fact]
    public async Task should_complete_dispose_within_bounded_time_when_handle_call_blocks()
    {
        // AC7 — disposal timing. A blocking RenewOrValidateLeaseAsync must not strand
        // DisposeAsync; the loop's cancellation token must propagate so the blocking call
        // unblocks promptly.
        using var blockSignal = new CancellationTokenSource();
        var handle = new BlockingLeaseHandle(_timeProvider.GetTimestamp(), blockSignal.Token);
        await using var sut = _CreateMonitor(handle);

        // Trigger an iteration that will block inside RenewOrValidateLeaseAsync.
        sut.TriggerImmediateValidation();
        await handle.Blocking.Bounded();

        // when — the bound is what proves the point: the blocking call ends only on a cancellation, and the
        // handle's other cancellation source (blockSignal) is not released until this method returns, so a
        // disposal that did not propagate its token cannot complete at all and fails here by name. How many
        // milliseconds a completed disposal took is scheduler noise, so it is not asserted.
        await sut.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then — the blocking call observed the monitor's own token rather than the test's external abort.
        handle.ExitedBeforeRelease.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_mark_lost_before_deadline_when_held_streak_is_followed_by_single_unknown()
    {
        // given - a Held streak followed by one transient Unknown. Neither moves the deadline, and an Unknown alone
        // never declares loss, so the lease stays live until the 9s deadline and is lost exactly there.
        // A long cadence keeps the cadence timer out of the window; iterations run only when triggered.
        var handle = new FakeLeaseHandle(_timeProvider)
        {
            LeaseDuration = TimeSpan.FromSeconds(10),
            MonitoringCadence = TimeSpan.FromSeconds(10),
        };
        for (var i = 0; i < 3; i++)
        {
            handle.Enqueue(LeaseMonitor.LeaseState.Held);
        }

        handle.Enqueue(new TimeoutException("transient"));

        await using var sut = _CreateMonitor(handle);

        await _RunIterationAndWait(sut, handle, expectedCount: 1);
        _timeProvider.Advance(TimeSpan.FromSeconds(3));
        await _RunIterationAndWait(sut, handle, expectedCount: 2);
        _timeProvider.Advance(TimeSpan.FromSeconds(3));
        await _RunIterationAndWait(sut, handle, expectedCount: 3);

        // when - the Unknown probe at 8s
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        await _RunIterationAndWait(sut, handle, expectedCount: 4);

        // then
        sut.LostToken.IsCancellationRequested.Should().BeFalse();

        // when
        _timeProvider.Advance(TimeSpan.FromSeconds(1));

        // then
        await _WaitForLossAsync(sut);
    }

    [Fact]
    public async Task should_keep_newer_deadline_when_older_renew_is_reported_after_newer_one()
    {
        // given - two renews: one sent at 2s with a 5s TTL, one sent at 4s with a 10s TTL. The store applied the
        // later send last, so the deadline is 4s + 10s - 1s = 13s. The older renew's 2s + 5s - 0.5s = 6.5s must not
        // replace it even when its success is reported last.
        var handle = new FakeLeaseHandle(_timeProvider) { MonitoringCadence = TimeSpan.FromSeconds(10) };
        await using var sut = _CreateMonitor(handle);
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        var olderSend = _timeProvider.GetTimestamp();
        _timeProvider.Advance(TimeSpan.FromSeconds(2));
        var newerSend = _timeProvider.GetTimestamp();

        // when
        sut.OnLeaseRenewed(newerSend, TimeSpan.FromSeconds(10));
        sut.OnLeaseRenewed(olderSend, TimeSpan.FromSeconds(5));
        _timeProvider.Advance(TimeSpan.FromSeconds(9) - TimeSpan.FromMilliseconds(1));
        await DistributedLockTestSupport.DrainUntilAsync(() => sut.LostToken.IsCancellationRequested, AbortToken);

        // then
        sut.LostToken.IsCancellationRequested.Should().BeFalse();

        // when
        _timeProvider.Advance(TimeSpan.FromMilliseconds(1));

        // then
        await _WaitForLossAsync(sut);
    }

    [Fact]
    public async Task should_not_mark_lost_when_renew_made_lease_non_expiring()
    {
        // given - a write lease renewed with an infinite TTL no longer expires in the store
        var handle = new FakeLeaseHandle(_timeProvider) { MonitoringCadence = TimeSpan.FromSeconds(10) };
        await using var sut = _CreateMonitor(handle);
        _timeProvider.Advance(TimeSpan.FromSeconds(1));

        // when
        sut.OnLeaseRenewed(_timeProvider.GetTimestamp(), Timeout.InfiniteTimeSpan);
        _timeProvider.Advance(TimeSpan.FromHours(1));
        await DistributedLockTestSupport.DrainUntilAsync(() => sut.LostToken.IsCancellationRequested, AbortToken);

        // then
        sut.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_mark_lost_when_queued_deadline_callback_runs_after_renew_made_lease_non_expiring()
    {
        // given - the deadline callback was already queued when a renew made the lease non-expiring
        var timeProvider = new CallbackCapturingTimeProvider();
        var handle = new FakeLeaseHandle(timeProvider) { MonitoringCadence = TimeSpan.FromSeconds(10) };
        await using var sut = new LeaseMonitor(handle, timeProvider, LoggerFactory.CreateLogger(nameof(LeaseMonitor)));
        timeProvider.Advance(TimeSpan.FromSeconds(1));
        sut.OnLeaseRenewed(timeProvider.GetTimestamp(), Timeout.InfiniteTimeSpan);

        // when
        timeProvider.RunCallbacks("DeadlineTimerState");
        await DistributedLockTestSupport.DrainUntilAsync(() => sut.LostToken.IsCancellationRequested, AbortToken);

        // then
        sut.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_shorten_deadline_on_shorter_renew_or_rearm_deadline_after_infinite_renew()
    {
        // given — 10-minute lease; renewing with 5 seconds must not pull the loss deadline earlier
        var handle = new FakeLeaseHandle(_timeProvider)
        {
            LeaseDuration = TimeSpan.FromMinutes(10),
            MonitoringCadence = TimeSpan.FromMinutes(5),
        };
        await using var sut = _CreateMonitor(handle);

        // when — shorter renew reported
        sut.OnLeaseRenewed(_timeProvider.GetTimestamp(), TimeSpan.FromSeconds(5));
        _timeProvider.Advance(TimeSpan.FromSeconds(6));
        await DistributedLockTestSupport.DrainUntilAsync(() => sut.LostToken.IsCancellationRequested, AbortToken);

        // then — still held because store does not shorten live leases
        sut.LostToken.IsCancellationRequested.Should().BeFalse();

        // and — once renewed as non-expiring, a subsequent finite renew (e.g., auto-extend tick) must not re-arm a deadline
        sut.OnLeaseRenewed(_timeProvider.GetTimestamp(), Timeout.InfiniteTimeSpan);
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        sut.OnLeaseRenewed(_timeProvider.GetTimestamp(), TimeSpan.FromSeconds(10));
        _timeProvider.Advance(TimeSpan.FromHours(1));
        await DistributedLockTestSupport.DrainUntilAsync(() => sut.LostToken.IsCancellationRequested, AbortToken);

        sut.LostToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_drain_loss_callbacks_before_dispose_returns_when_deadline_races_dispose()
    {
        // given — pause _SetState inside _logger.Log (after state flips to Lost) while DisposeAsync starts
        var handle = new FakeLeaseHandle(_timeProvider) { MonitoringCadence = TimeSpan.FromSeconds(10) };
        var enteredLogger = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowLoggerExit = new ManualResetEventSlim();
        var logger = new BlockingStateChangeLogger(enteredLogger, allowLoggerExit);

        var sut = new LeaseMonitor(handle, _timeProvider, logger);
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowCallbackExit = new ManualResetEventSlim();
        var callbackCompleted = false;

        sut.LostToken.Register(() =>
        {
            callbackStarted.TrySetResult();
            allowCallbackExit.Wait(AbortToken);
            Volatile.Write(ref callbackCompleted, true);
        });

        Task? deadlineTask = null;

        try
        {
            // when — advance past the loss deadline on a worker thread so _OnDeadlineReached blocks in the logger
            deadlineTask = Task.Run(() => _timeProvider.Advance(TimeSpan.FromSeconds(10)), AbortToken);
            await enteredLogger.Task.Bounded();

            var disposeTask = sut.DisposeAsync().AsTask();
            await DistributedLockTestSupport.DrainUntilAsync(() => disposeTask.IsCompleted, AbortToken);

            // then — DisposeAsync must NOT have completed and disposed _handleLostSource while _SetState is still running
            disposeTask.IsCompleted.Should().BeFalse();

            allowLoggerExit.Set();
            await deadlineTask.Bounded();
            await callbackStarted.Task.Bounded();
            disposeTask.IsCompleted.Should().BeFalse();

            allowCallbackExit.Set();
            await disposeTask.Bounded();
            Volatile.Read(ref callbackCompleted).Should().BeTrue();
        }
        finally
        {
            allowLoggerExit.Set();
            allowCallbackExit.Set();

            if (deadlineTask is not null)
            {
                await deadlineTask.Bounded();
            }
        }
    }

    private sealed class BlockingStateChangeLogger(TaskCompletionSource entered, ManualResetEventSlim allowExit)
        : ILogger
    {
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
            if (eventId.Id == 30 && formatter(state, exception).Contains("Lost", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                allowExit.Wait();
            }
        }
    }

    private static async Task _WaitForLossAsync(LeaseMonitor sut)
    {
        var lostSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = sut.LostToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            lostSignal
        );
        await lostSignal.Task.Bounded();
        sut.LostToken.IsCancellationRequested.Should().BeTrue();
    }

    private static async Task _RunIterationAndWait(LeaseMonitor sut, FakeLeaseHandle handle, int expectedCount)
    {
        sut.TriggerImmediateValidation();
        await handle.WhenInvokedAsync(expectedCount).Bounded();
    }

    private LeaseMonitor _CreateMonitor(FakeLeaseHandle handle)
    {
        return new LeaseMonitor(handle, _timeProvider, LoggerFactory.CreateLogger(nameof(LeaseMonitor)));
    }

    private LeaseMonitor _CreateMonitor(LeaseMonitor.ILeaseHandle handle)
    {
        return new LeaseMonitor(handle, _timeProvider, LoggerFactory.CreateLogger(nameof(LeaseMonitor)));
    }

    private sealed class BlockingLeaseHandle(long acquireTimestamp, CancellationToken externalAbort)
        : LeaseMonitor.ILeaseHandle
    {
        public string Resource => "blocking-resource";
        public string LeaseId => "blocking-lock";
        public TimeSpan LeaseDuration => TimeSpan.FromSeconds(10);
        public TimeSpan MonitoringCadence => TimeSpan.FromSeconds(5);
        public long AcquireTimestamp => acquireTimestamp;
        public TimeSpan StorageDeadline => TimeSpan.FromSeconds(5);
        public bool IsBlocking { get; private set; }
        public bool ExitedBeforeRelease { get; private set; }

        /// <summary>Completes once the monitor's probe is parked inside <see cref="RenewOrValidateLeaseAsync"/>.</summary>
        public Task Blocking => _blocking.Task;

        private readonly TaskCompletionSource _blocking = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LeaseMonitor.LeaseState> RenewOrValidateLeaseAsync(CancellationToken cancellationToken)
        {
            IsBlocking = true;
            _blocking.TrySetResult();

            try
            {
                // Block until the disposal token (passed by the monitor loop) cancels.
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, externalAbort);
                await Task.Delay(Timeout.Infinite, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ExitedBeforeRelease = true;
                throw;
            }

            return LeaseMonitor.LeaseState.Held;
        }
    }

    [Fact]
    public async Task should_not_deadlock_when_callback_disposes_monitor()
    {
        // given
        var handle = new FakeLeaseHandle(_timeProvider);
        handle.Enqueue(LeaseMonitor.LeaseState.Lost);
        await using var sut = _CreateMonitor(handle);

        var callbackInvoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.LostToken.Register(() =>
        {
            callbackInvoked.TrySetResult();
            sut.DisposeAsync().AsTask().GetAwaiter().GetResult();
            callbackCompleted.TrySetResult();
        });

        // when
        sut.TriggerImmediateValidation();

        // Wait for the callback to be invoked. Generous timeout so a starved continuation under
        // heavy parallel load fails the assertion below rather than timing out spuriously here.
        await callbackInvoked.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // then
        // Synchronous callback disposal should complete without hanging/deadlocking.
        await callbackCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
        sut.MonitoringTask.IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_deadlock_when_callback_disposes_monitor_while_probe_is_in_flight()
    {
        // given - the store has not answered the probe, so the monitoring loop is still running when the deadline passes
        var handle = new BlockingLeaseHandle(_timeProvider.GetTimestamp(), AbortToken);
        await using var sut = _CreateMonitor(handle);
        var callbackCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sut.LostToken.Register(() =>
        {
            // Dispose has to wait for that loop, so it resumes on another thread than this callback's.
            sut.DisposeAsync().AsTask().GetAwaiter().GetResult();
            callbackCompleted.TrySetResult();
        });
        sut.TriggerImmediateValidation();
        await handle.Blocking.Bounded();

        // when - the loss deadline is 9s: the 10s lease less its 1s margin
        _timeProvider.Advance(TimeSpan.FromSeconds(9));

        // then
        await callbackCompleted.Task.Bounded();
        sut.MonitoringTask.IsCompleted.Should().BeTrue();
    }
}
