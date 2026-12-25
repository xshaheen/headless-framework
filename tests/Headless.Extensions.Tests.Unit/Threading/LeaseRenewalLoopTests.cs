// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.Threading;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Threading;

public sealed class LeaseRenewalLoopTests : TestBase
{
    private static readonly TimeSpan _Lease = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _Interval = TimeSpan.FromSeconds(10);

    private readonly TimerSignalingFakeTimeProvider _clock = new();
    private readonly FakeTimeProvider _timeoutClock = new();
    private readonly ConcurrentQueue<Exception> _failures = new();
    private readonly ConcurrentQueue<Exception?> _losses = new();
    private int _calls;

    [Fact]
    public async Task should_not_renew_when_the_work_ends_within_one_interval()
    {
        // given
        await using var loop = _Start(_ => ValueTask.FromResult(LeaseRenewalOutcome.Renewed));
        await _clock.WaitForTimerAsync(AbortToken);
        _clock.Advance(_Interval - TimeSpan.FromTicks(1));

        // when
        await loop.StopAsync().Bounded();
        _clock.Advance(_Interval * 3);

        // then
        Volatile.Read(ref _calls).Should().Be(0);
        loop.IsLost.Should().BeFalse();
        loop.WorkToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_the_work_running_when_each_failed_renewal_is_followed_by_a_confirmed_one()
    {
        // given: a confirmed renewal restarts the lease, so the second failure is again the first in a row
        await using var loop = _Start(_ =>
            Volatile.Read(ref _calls) % 2 == 1
                ? throw new TimeoutException("store blip")
                : ValueTask.FromResult(LeaseRenewalOutcome.Renewed)
        );

        // when
        for (var tick = 0; tick < 4; tick++)
        {
            await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        }

        await loop.StopAsync().Bounded();

        // then
        Volatile.Read(ref _calls).Should().Be(4);
        _failures.Should().HaveCount(2).And.AllBeOfType<TimeoutException>();
        _losses.Should().BeEmpty();
        loop.IsLost.Should().BeFalse();
        loop.WorkToken.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task should_cancel_the_work_only_once_failures_could_let_the_confirmed_lease_lapse()
    {
        // given
        var storeDown = new TimeoutException("store down");
        await using var loop = _Start(_ => throw storeDown);

        // when: the first failure leaves one more tick before the lease ends
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await _clock.WaitForTimerAsync(AbortToken);

        // then
        loop.IsLost.Should().BeFalse();
        loop.WorkToken.IsCancellationRequested.Should().BeFalse();
        _failures.Should().ContainSingle().Which.Should().BeSameAs(storeDown);

        // when: the second failure leaves none
        _clock.Advance(_Interval);
        await loop.StopAsync().Bounded();

        // then
        loop.IsLost.Should().BeTrue();
        loop.WorkToken.IsCancellationRequested.Should().BeTrue();
        _failures.Should().ContainSingle();
        _losses.Should().ContainSingle().Which.Should().BeSameAs(storeDown);
    }

    [Fact]
    public async Task should_cancel_the_work_and_stop_renewing_when_a_renewal_answers_lost()
    {
        // given
        await using var loop = _Start(_ => ValueTask.FromResult(LeaseRenewalOutcome.Lost));

        // when
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await loop.Completion.Bounded();

        // then
        loop.IsLost.Should().BeTrue();
        loop.WorkToken.IsCancellationRequested.Should().BeTrue();
        _losses.Should().ContainSingle().Which.Should().BeNull();
        _failures.Should().BeEmpty();
        Volatile.Read(ref _calls).Should().Be(1);
    }

    [Fact]
    public async Task should_stop_renewing_and_keep_the_work_running_when_the_store_cannot_renew()
    {
        // given
        await using var loop = _Start(_ => ValueTask.FromResult(LeaseRenewalOutcome.CannotRenew));

        // when
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await loop.Completion.Bounded();

        // then
        Volatile.Read(ref _calls).Should().Be(1);
        _losses.Should().BeEmpty();
        loop.IsLost.Should().BeFalse();
        loop.WorkToken.IsCancellationRequested.Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_wait_for_the_renewal_in_flight_and_observe_its_answer_when_stopped(bool leaseLost)
    {
        // given
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<LeaseRenewalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var loop = _Start(token =>
        {
            started.TrySetResult(token);
            return new ValueTask<LeaseRenewalOutcome>(answer.Task.Bounded());
        });
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        var renewalToken = await started.Task.Bounded();

        // when
        var stop = loop.StopAsync().AsTask();

        // then
        stop.IsCompleted.Should().BeFalse("the renewal in flight has not answered yet");
        renewalToken.IsCancellationRequested.Should().BeFalse("a cancelled renewal may still have committed");

        // when
        answer.SetResult(leaseLost ? LeaseRenewalOutcome.Lost : LeaseRenewalOutcome.Renewed);
        await stop.Bounded();

        // then
        loop.IsLost.Should().Be(leaseLost);
        Volatile.Read(ref _calls).Should().Be(1);
    }

    [Fact]
    public async Task should_make_every_caller_wait_for_the_renewal_in_flight_when_stopped_and_disposed_together()
    {
        // given
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<LeaseRenewalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var loop = _Start(_ =>
        {
            started.TrySetResult();
            return new ValueTask<LeaseRenewalOutcome>(answer.Task.Bounded());
        });
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await started.Task.Bounded();

        // when
        Task[] callers = [loop.StopAsync().AsTask(), loop.DisposeAsync().AsTask(), loop.StopAsync().AsTask()];

        // then
        callers.Should().OnlyContain(caller => !caller.IsCompleted);

        // when
        answer.SetResult(LeaseRenewalOutcome.Renewed);
        await Task.WhenAll(callers).Bounded();
        await loop.StopAsync().Bounded();

        // then
        loop.IsLost.Should().BeFalse();
    }

    [Fact]
    public async Task should_report_the_loss_before_it_cancels_the_work()
    {
        // given
        LeaseRenewalLoop? started = null;
        (bool IsLost, bool WorkCancelled)? seen = null;
        await using var loop = _Start(
            _ => ValueTask.FromResult(LeaseRenewalOutcome.Lost),
            onLost: _ => seen = (started!.IsLost, started.WorkToken.IsCancellationRequested)
        );
        started = loop;

        // when
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await loop.Completion.Bounded();

        // then
        seen.Should().Be((true, false));
        loop.WorkToken.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task should_count_the_lease_from_the_start_of_a_slow_renewal()
    {
        // given: a first renewal that takes one interval to confirm the lease, then a store that is down
        await using var loop = _Start(_ =>
        {
            if (Volatile.Read(ref _calls) > 1)
            {
                throw new TimeoutException("store down");
            }

            _clock.Advance(_Interval);
            return ValueTask.FromResult(LeaseRenewalOutcome.Renewed);
        });

        // when: the next tick is two intervals after the confirmed renewal started, which leaves no room for another
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await loop.Completion.Bounded();

        // then
        loop.IsLost.Should().BeTrue();
        _failures.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(30)]
    public void should_reject_an_interval_that_cannot_keep_the_lease(int intervalSeconds)
    {
        // when
        var act = () =>
            _Start(_ => ValueTask.FromResult(LeaseRenewalOutcome.Renewed), TimeSpan.FromSeconds(intervalSeconds));

        // then
        act.Should().Throw<ArgumentException>().WithParameterName("interval");
        _clock.TimersCreated.Should().Be(0);
    }

    [Fact]
    public async Task should_end_a_hung_renewal_after_one_interval_on_the_timeout_clock()
    {
        // given: a renewal that ends only when its token does
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var loop = _Start(token => _HangUntilCancelledAsync(started, token));
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        var renewalToken = await started.Task.Bounded();

        // when: the first clock stands still from here on
        _timeoutClock.Advance(_Interval - TimeSpan.FromTicks(1));
        renewalToken.IsCancellationRequested.Should().BeFalse();
        _timeoutClock.Advance(TimeSpan.FromTicks(1));

        // then: the loop is waiting for its next tick again
        await _clock.WaitForTimerAsync(AbortToken);
        _failures.Should().ContainSingle().Which.Should().BeAssignableTo<OperationCanceledException>();
        loop.IsLost.Should().BeFalse();
    }

    [Fact]
    public async Task should_cancel_the_work_by_the_end_of_the_confirmed_lease_when_a_late_failure_is_followed_by_a_hung_renewal()
    {
        // given: a first renewal, started at 10 seconds, that fails at 19.5, and a second that never answers
        var storeDown = new TimeoutException("store down");
        var hung = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var loop = _Start(token =>
        {
            if (Volatile.Read(ref _calls) > 1)
            {
                return _HangUntilCancelledAsync(hung, token);
            }

            _AdvanceBoth(TimeSpan.FromSeconds(9.5));
            throw storeDown;
        });
        await _clock.WaitForTimerAsync(AbortToken);
        _AdvanceBoth(_Interval);

        // and: the second starts at 29.5 seconds, half a second before the 30-second lease ends
        await _clock.WaitForTimerAsync(AbortToken);
        _AdvanceBoth(_Interval);
        await hung.Task.Bounded();
        loop.IsLost.Should().BeFalse();

        // when: the lease ends
        _AdvanceBoth(TimeSpan.FromSeconds(0.5));
        await loop.Completion.Bounded();

        // then
        loop.IsLost.Should().BeTrue();
        loop.WorkToken.IsCancellationRequested.Should().BeTrue();
        _failures.Should().ContainSingle().Which.Should().BeSameAs(storeDown);
        _losses.Should().ContainSingle().Which.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task should_leave_the_work_half_of_the_remaining_lease_to_stop_when_a_retried_renewal_hangs()
    {
        // given: a renewal that fails at once at 10 seconds, and a second, at 20, that never answers
        var hung = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var loop = _Start(token =>
            Volatile.Read(ref _calls) > 1
                ? _HangUntilCancelledAsync(hung, token)
                : throw new TimeoutException("store down")
        );
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        var renewalToken = await hung.Task.Bounded();

        // when
        _timeoutClock.Advance((_Interval / 2) - TimeSpan.FromMilliseconds(1));
        var endedEarly = renewalToken.IsCancellationRequested;
        _AdvanceBoth(TimeSpan.FromMilliseconds(1));
        await loop.Completion.Bounded();

        // then
        endedEarly.Should().BeFalse();
        loop.IsLost.Should().BeTrue();
        loop.WorkToken.IsCancellationRequested.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_cancel_the_work_without_another_renewal_when_the_lease_ended_during_the_wait(
        bool afterAFailure
    )
    {
        // given
        var storeDown = new TimeoutException("store down");
        await using var loop = _Start(_ => throw storeDown);
        if (afterAFailure)
        {
            await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        }

        await _clock.WaitForTimerAsync(AbortToken);
        var callsBefore = Volatile.Read(ref _calls);

        // when: the host was paused, so the wait ends only once the lease has
        _clock.Advance(_Lease);
        await loop.Completion.Bounded();

        // then
        Volatile.Read(ref _calls).Should().Be(callsBefore);
        loop.IsLost.Should().BeTrue();
        loop.WorkToken.IsCancellationRequested.Should().BeTrue();
        _losses.Should().ContainSingle().Which.Should().BeSameAs(afterAFailure ? storeDown : null);
    }

    [Fact]
    public async Task should_keep_renewing_until_stopped_when_the_caller_cancels_the_work()
    {
        // given
        using var caller = new CancellationTokenSource();
        await using var loop = _Start(_ => ValueTask.FromResult(LeaseRenewalOutcome.Renewed), caller: caller);

        // when
        await caller.CancelAsync();
        await _clock.AdvanceOnTimerAsync(_Interval, AbortToken);
        await loop.StopAsync().Bounded();

        // then
        loop.WorkToken.IsCancellationRequested.Should().BeTrue();
        loop.IsLost.Should().BeFalse();
        Volatile.Read(ref _calls).Should().Be(1);
    }

    [Fact]
    public async Task should_renew_a_shorter_taken_lease_at_a_third_of_it_and_then_on_the_full_cadence()
    {
        // given: a 15-second lease taken two seconds before the loop starts
        var takenAt = _clock.GetTimestamp();
        _clock.Advance(TimeSpan.FromSeconds(2));
        await using var loop = _StartTaken(takenAt, TimeSpan.FromSeconds(15), _ =>
            ValueTask.FromResult(LeaseRenewalOutcome.Renewed)
        );

        // when: the lease is five seconds old
        await _clock.WaitForTimerAsync(AbortToken);
        _clock.Advance(TimeSpan.FromSeconds(3) - TimeSpan.FromTicks(1));
        var callsBeforeAThird = Volatile.Read(ref _calls);
        _clock.Advance(TimeSpan.FromTicks(1));
        await _clock.WaitForTimerAsync(AbortToken);
        var callsAtAThird = Volatile.Read(ref _calls);

        // and: the renewal granted the full lease
        _clock.Advance(_Interval - TimeSpan.FromTicks(1));
        var callsBeforeTheInterval = Volatile.Read(ref _calls);
        _clock.Advance(TimeSpan.FromTicks(1));
        await loop.StopAsync().Bounded();

        // then
        callsBeforeAThird.Should().Be(0);
        callsAtAThird.Should().Be(1);
        callsBeforeTheInterval.Should().Be(1);
        Volatile.Read(ref _calls).Should().Be(2);
        loop.IsLost.Should().BeFalse();
    }

    [Fact]
    public async Task should_renew_a_taken_lease_at_once_when_a_third_of_it_has_already_passed()
    {
        // given
        var takenAt = _clock.GetTimestamp();
        _clock.Advance(TimeSpan.FromSeconds(5));

        // when
        await using var loop = _StartTaken(takenAt, TimeSpan.FromSeconds(15), _ =>
            ValueTask.FromResult(LeaseRenewalOutcome.Renewed)
        );
        await _clock.WaitForTimerAsync(AbortToken);
        await loop.StopAsync().Bounded();

        // then
        Volatile.Read(ref _calls).Should().Be(1);
        loop.IsLost.Should().BeFalse();
    }

    [Fact]
    public async Task should_cancel_the_work_once_failures_could_let_the_shorter_taken_lease_lapse()
    {
        // given
        var storeDown = new TimeoutException("store down");
        await using var loop = _StartTaken(_clock.GetTimestamp(), TimeSpan.FromSeconds(15), _ => throw storeDown);

        // when: the first failure, at five seconds, leaves one more tick before the lease ends
        await _clock.AdvanceOnTimerAsync(TimeSpan.FromSeconds(5), AbortToken);
        await _clock.WaitForTimerAsync(AbortToken);
        var lostAfterOneFailure = loop.IsLost;

        // and: the second, at ten seconds, leaves none
        _clock.Advance(TimeSpan.FromSeconds(5));
        await loop.StopAsync().Bounded();

        // then
        lostAfterOneFailure.Should().BeFalse();
        loop.IsLost.Should().BeTrue();
        loop.WorkToken.IsCancellationRequested.Should().BeTrue();
        _losses.Should().ContainSingle().Which.Should().BeSameAs(storeDown);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public void should_reject_a_taken_lease_that_is_empty_or_longer_than_a_renewal_grants(int takenSeconds)
    {
        // when
        var act = () =>
            _StartTaken(_clock.GetTimestamp(), TimeSpan.FromSeconds(takenSeconds), _ =>
                ValueTask.FromResult(LeaseRenewalOutcome.Renewed)
            );

        // then
        act.Should().Throw<ArgumentException>().WithParameterName("takenDuration");
        _clock.TimersCreated.Should().Be(0);
    }

    private void _AdvanceBoth(TimeSpan delta)
    {
        // The timeout clock first: the loop reads what is left of the lease on the other one.
        _timeoutClock.Advance(delta);
        _clock.Advance(delta);
    }

    private static async ValueTask<LeaseRenewalOutcome> _HangUntilCancelledAsync(
        TaskCompletionSource<CancellationToken> started,
        CancellationToken token
    )
    {
        var hung = new TaskCompletionSource<LeaseRenewalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = token.Register(() => hung.TrySetCanceled(token));
        started.TrySetResult(token);

        // Bounded, because disposing the loop waits for this call: a broken time limit must fail the test, not hang it.
        return await hung.Task.Bounded();
    }

    private LeaseRenewalLoop _StartTaken(
        long takenAt,
        TimeSpan takenDuration,
        Func<CancellationToken, ValueTask<LeaseRenewalOutcome>> renew
    )
    {
        return LeaseRenewalLoop.Start(
            takenAt,
            takenDuration,
            _Lease,
            _Interval,
            token =>
            {
                Interlocked.Increment(ref _calls);
                return renew(token);
            },
            _failures.Enqueue,
            _losses.Enqueue,
            _clock,
            _timeoutClock,
            AbortToken
        );
    }

    private LeaseRenewalLoop _Start(
        Func<CancellationToken, ValueTask<LeaseRenewalOutcome>> renew,
        TimeSpan? interval = null,
        Action<Exception?>? onLost = null,
        CancellationTokenSource? caller = null
    )
    {
        return LeaseRenewalLoop.Start(
            _Lease,
            interval ?? _Interval,
            token =>
            {
                Interlocked.Increment(ref _calls);
                return renew(token);
            },
            _failures.Enqueue,
            onLost ?? _losses.Enqueue,
            _clock,
            _timeoutClock,
            caller?.Token ?? AbortToken
        );
    }
}
