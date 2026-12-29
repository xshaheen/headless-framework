// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using Nito.AsyncEx;

namespace Tests.Threading;

public sealed class AsyncExExtensionsTests : TestBase
{
    #region SafeWaitAsync(CancellationToken) — swallows the wait-token cancellation

    // NOTE: the CT overloads receive a single opaque token and cannot tell a caller token from a
    // timeout/linked token. In-repo callers (DistributedLocks LeaseMonitor/DistributedLock/Semaphore)
    // pass timeout/linked tokens and rely on this swallow as the normal loop tick, so the overloads
    // intentionally swallow cancellation here.

    [Fact]
    public async Task safe_wait_async_swallows_cancellation_for_auto_reset_event()
    {
        // given — an event that is never set and an already-cancelled wait token
        var resetEvent = new AsyncAutoResetEvent();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = async () => await resetEvent.SafeWaitAsync(cts.Token);

        // then — the CT overload returns silently when its wait token is cancelled
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task safe_wait_async_swallows_cancellation_for_manual_reset_event()
    {
        // given
        var resetEvent = new AsyncManualResetEvent();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = async () => await resetEvent.SafeWaitAsync(cts.Token);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task safe_wait_async_swallows_cancellation_for_countdown_event()
    {
        // given
        var countdownEvent = new AsyncCountdownEvent(1);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = async () => await countdownEvent.SafeWaitAsync(cts.Token);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task safe_wait_async_completes_without_throwing_when_event_is_already_set()
    {
        // given — event already set (ctor arg), token never cancelled
        var resetEvent = new AsyncManualResetEvent(true);

        // when
        var act = async () => await resetEvent.SafeWaitAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    #endregion

    #region SafeWaitAsync(timeout) — still swallows the internal timeout

    [Fact]
    public async Task safe_wait_async_swallows_timeout_for_auto_reset_event()
    {
        // given — an event that is never set, so the internal timeout token fires
        var resetEvent = new AsyncAutoResetEvent();

        // when
        var act = async () => await resetEvent.SafeWaitAsync(TimeSpan.FromMilliseconds(10));

        // then — the timeout overload returns silently (the OCE is from the internal token, not a caller)
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task safe_wait_async_swallows_timeout_for_manual_reset_event()
    {
        // given — an event that is never set, so the internal timeout token fires
        var resetEvent = new AsyncManualResetEvent();

        // when
        var act = async () => await resetEvent.SafeWaitAsync(TimeSpan.FromMilliseconds(10), AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task safe_wait_async_swallows_caller_cancellation_for_countdown_event_with_timeout()
    {
        // given — a countdown that never reaches zero and an already-cancelled caller token
        var countdownEvent = new AsyncCountdownEvent(1);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = async () => await countdownEvent.SafeWaitAsync(TimeSpan.FromMinutes(1), cts.Token);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task safe_wait_async_returns_task_that_completes_successfully_when_wait_times_out()
    {
        // given
        var resetEvent = new AsyncAutoResetEvent();

        // when
        var task = resetEvent.SafeWaitAsync(TimeSpan.FromMilliseconds(10), AbortToken);
        await task;

        // then — the timeout is reported as a normal completion, never as a canceled task
        task.IsCompletedSuccessfully.Should().BeTrue();
    }

    #endregion

    #region SafeWaitAsync — waits until the event is set

    [Fact]
    public async Task safe_wait_async_stays_pending_until_an_auto_reset_event_is_set()
    {
        // given
        var resetEvent = new AsyncAutoResetEvent();
        var waiterWithTimeout = resetEvent.SafeWaitAsync(TimeSpan.FromHours(1), AbortToken);
        var waiter = resetEvent.SafeWaitAsync(AbortToken);
        waiterWithTimeout.IsCompleted.Should().BeFalse();
        waiter.IsCompleted.Should().BeFalse();

        // when — an auto-reset event frees one waiter per signal
        resetEvent.Set();
        resetEvent.Set();

        // then
        await waiterWithTimeout.Bounded();
        await waiter.Bounded();
    }

    [Fact]
    public async Task safe_wait_async_stays_pending_until_a_manual_reset_event_is_set()
    {
        // given
        var resetEvent = new AsyncManualResetEvent();
        var waiterWithTimeout = resetEvent.SafeWaitAsync(TimeSpan.FromHours(1), AbortToken);
        var waiter = resetEvent.SafeWaitAsync(AbortToken);
        waiterWithTimeout.IsCompleted.Should().BeFalse();
        waiter.IsCompleted.Should().BeFalse();

        // when
        resetEvent.Set();

        // then
        await waiterWithTimeout.Bounded();
        await waiter.Bounded();
    }

    #endregion

    #region WaitAsync(AsyncCountdownEvent, timeout) — cancels the loser

    [Fact]
    public async Task countdown_wait_async_returns_when_event_signals_before_timeout()
    {
        // given — a long timeout driven by a fake clock that we never advance
        var clock = new LiveTimerCountingTimeProvider();
        var countdownEvent = new AsyncCountdownEvent(1);
        var waiter = countdownEvent.WaitAsync(TimeSpan.FromSeconds(30), clock, AbortToken);
        clock.LiveTimers.Should().Be(1);

        // when — signalling completes the wait; the delay timer must be cancelled so this returns promptly
        countdownEvent.Signal();

        // then — completes without advancing the clock, and leaves no timer armed for the rest of the timeout
        await waiter.Bounded();
        clock.LiveTimers.Should().Be(0);
    }

    [Fact]
    public async Task countdown_wait_async_throws_when_the_caller_cancels()
    {
        // given — neither the event nor the timeout can end this wait
        var countdownEvent = new AsyncCountdownEvent(1);
        using var cts = new CancellationTokenSource();
        var waiter = countdownEvent.WaitAsync(TimeSpan.FromSeconds(30), new FakeTimeProvider(), cts.Token);

        // when
        await cts.CancelAsync();

        // then — a silent return would read as "signalled or timed out"
        var act = async () => await waiter;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task countdown_wait_async_returns_without_throwing_when_timeout_elapses()
    {
        // given — a countdown that never signals, so only the timeout can complete the wait
        var clock = new FakeTimeProvider();
        var countdownEvent = new AsyncCountdownEvent(1);
        var waiter = countdownEvent.WaitAsync(TimeSpan.FromSeconds(30), clock, AbortToken);

        // when — advancing the provided clock fires the timeout
        clock.Advance(TimeSpan.FromSeconds(30));

        // then — the timeout path returns without throwing
        var act = async () => await waiter;
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task countdown_wait_async_does_not_time_out_on_real_time_when_using_fake_clock()
    {
        // given — timeout is scheduled on the fake clock, so real time passing must not complete it
        var clock = new FakeTimeProvider();
        var countdownEvent = new AsyncCountdownEvent(1);

        // when
        var waiter = countdownEvent.WaitAsync(TimeSpan.FromSeconds(30), clock, AbortToken);
        // real-wait: the test proves that real time passing does not complete a timeout scheduled on the fake clock
        await Task.Delay(TimeSpan.FromMilliseconds(50), AbortToken);

        // then — neither signalled nor advanced, so the wait is still pending
        waiter.IsCompleted.Should().BeFalse();

        // cleanup
        countdownEvent.Signal();
        await waiter;
    }

    [Fact]
    public async Task wait_async_preserves_caller_cancellation_token_for_reset_events()
    {
        // given
        var autoReset = new AsyncAutoResetEvent();
        var manualReset = new AsyncManualResetEvent();
        using var autoCts = new CancellationTokenSource();
        using var manualCts = new CancellationTokenSource();

        // when
        var autoWait = autoReset.WaitAsync(TimeSpan.FromSeconds(10), autoCts.Token);
        var manualWait = manualReset.WaitAsync(TimeSpan.FromSeconds(10), manualCts.Token);

        await autoCts.CancelAsync();
        await manualCts.CancelAsync();

        // then
        var autoEx = (
            await FluentActions.Awaiting(() => autoWait).Should().ThrowAsync<OperationCanceledException>()
        ).Which;
        autoEx.CancellationToken.Should().Be(autoCts.Token);

        var manualEx = (
            await FluentActions.Awaiting(() => manualWait).Should().ThrowAsync<OperationCanceledException>()
        ).Which;
        manualEx.CancellationToken.Should().Be(manualCts.Token);
    }

    [Fact]
    public async Task countdown_wait_async_validates_delay_before_registering_waiter()
    {
        // given
        var clock = new FakeTimeProvider();
        var countdownEvent = new AsyncCountdownEvent(1);

        // when
        var act = async () => await countdownEvent.WaitAsync(TimeSpan.FromSeconds(-2), clock, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();

        var mreField = typeof(AsyncCountdownEvent).GetField(
            "_mre",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
        )!;
        var mre = mreField.GetValue(countdownEvent)!;
        var tcsField = mre.GetType()
            .GetField("_tcs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var tcs = tcsField.GetValue(mre)!;
        var task = (Task)tcs.GetType().GetProperty("Task")!.GetValue(tcs)!;

        // No continuation should have been attached to the underlying event's task.
        var continuationField = typeof(Task).GetField(
            "m_continuationObject",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
        )!;
        continuationField.GetValue(task).Should().BeNull();
    }

    #endregion
}
