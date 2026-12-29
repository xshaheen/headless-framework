// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.Helpers;

public sealed class TimerSignalingFakeTimeProviderTests : TestBase
{
    private static readonly TimeSpan _Short = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _Long = TimeSpan.FromSeconds(5);

    [Fact]
    public void should_start_at_the_given_time()
    {
        var start = new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

        new TimerSignalingFakeTimeProvider(start).GetUtcNow().Should().Be(start);
    }

    [Fact]
    public void should_count_every_timer_created()
    {
        var clock = new TimerSignalingFakeTimeProvider();

        using var first = _Arm(clock, _Short);
        using var second = _Arm(clock, _Long);

        clock.TimersCreated.Should().Be(2);
    }

    [Fact]
    public async Task should_fire_a_timer_advanced_after_its_signal()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var created = clock.WatchForTimer(_Short);
        var delay = _DelayAsync(clock, _Short);

        await created.Bounded();
        clock.Advance(_Short);

        await delay.Bounded();
    }

    [Fact]
    public async Task should_complete_when_timer_created_for_a_timer_that_already_exists()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        await using var timer = _Arm(clock, _Short);

        var created = clock.WhenTimerCreated(_Short);

        created.IsCompletedSuccessfully.Should().BeTrue();
        await created;
    }

    [Fact]
    public async Task should_complete_when_timer_created_only_for_the_matching_due_time()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var created = clock.WhenTimerCreated(_Long);

        await using var other = _Arm(clock, _Short);
        created.IsCompleted.Should().BeFalse();
        await using var matching = _Arm(clock, _Long);

        await created.Bounded();
    }

    [Fact]
    public async Task should_complete_when_timers_created_once_the_total_is_reached()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        await using var first = _Arm(clock, _Short);
        var one = clock.WhenTimersCreated(1);
        var two = clock.WhenTimersCreated(2);

        one.IsCompletedSuccessfully.Should().BeTrue();
        two.IsCompleted.Should().BeFalse();
        await using var second = _Arm(clock, _Short);

        await two.Bounded();
    }

    [Fact]
    public async Task should_not_match_a_watch_against_a_timer_created_before_it()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        await using var earlier = _Arm(clock, _Short);

        var watched = clock.WatchForTimer(_Short);

        watched.IsCompleted.Should().BeFalse();
        await using var later = _Arm(clock, _Short);
        await watched.Bounded();
    }

    [Fact]
    public async Task should_consume_timers_once_each_in_creation_order()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        await using var first = _Arm(clock, _Short);
        await using var second = _Arm(clock, _Long);

        var one = await clock.WaitForTimerAsync(AbortToken);
        var two = await clock.WaitForTimerAsync(AbortToken);

        one.Should().Be(_Short);
        two.Should().Be(_Long);
        clock.TryTakeTimer(out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_wait_for_a_timer_created_after_the_wait_started()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var next = clock.WaitForTimerAsync(AbortToken);

        next.IsCompleted.Should().BeFalse();
        await using var timer = _Arm(clock, _Long);

        (await next).Should().Be(_Long);
    }

    [Fact]
    public async Task should_skip_other_timers_when_waiting_for_a_due_time()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        await using var other = _Arm(clock, _Short);
        await using var matching = _Arm(clock, _Long);
        await using var after = _Arm(clock, _Short);

        await clock.WaitForTimerAsync(_Long, AbortToken);

        clock.TryTakeTimer(out var remaining).Should().BeTrue();
        remaining.Should().Be(_Short);
    }

    [Fact]
    public async Task should_return_the_first_timer_that_matches_a_predicate()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        await using var other = _Arm(clock, _Short);
        await using var matching = _Arm(clock, _Long);

        var dueTime = await clock.WaitForTimerAsync(due => due > _Short, AbortToken);

        dueTime.Should().Be(_Long);
        clock.TryTakeTimer(out _).Should().BeFalse();
    }

    [Fact]
    public void should_take_a_waiting_timer_without_waiting()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        clock.TryTakeTimer(out _).Should().BeFalse();
        using var timer = _Arm(clock, _Long);

        clock.TryTakeTimer(out var dueTime).Should().BeTrue();

        dueTime.Should().Be(_Long);
    }

    [Fact]
    public async Task should_end_a_wait_for_the_next_timer_when_cancelled()
    {
        var clock = new TimerSignalingFakeTimeProvider();

        var act = () => clock.WaitForTimerAsync(new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_advance_only_after_the_next_timer_exists()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var start = clock.GetUtcNow();
        var advance = clock.AdvanceOnTimerAsync(_Short, AbortToken);

        advance.IsCompleted.Should().BeFalse();
        clock.GetUtcNow().Should().Be(start);
        var delay = _DelayAsync(clock, _Short);

        await advance;
        await delay.Bounded();
        clock.GetUtcNow().Should().Be(start + _Short);
    }

    [Fact]
    public async Task should_advance_once_per_timer_until_done()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var start = clock.GetUtcNow();
        var fired = 0;
        List<ITimer> timers = [];

        // Each timer arms the next one as it fires, as a loop that waits on the clock does.
        void arm() =>
            timers.Add(
                clock.CreateTimer(
                    _ =>
                    {
                        fired++;
                        arm();
                    },
                    state: null,
                    _Short,
                    Timeout.InfiniteTimeSpan
                )
            );

        arm();

        await clock.AdvanceUntilAsync(() => fired >= 3, _Short, AbortToken);

        fired.Should().Be(3);
        (clock.GetUtcNow() - start).Should().Be(_Short * 3);

        foreach (var timer in timers)
        {
            await timer.DisposeAsync();
        }
    }

    [Fact]
    public async Task should_not_wait_for_a_timer_when_already_done()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var start = clock.GetUtcNow();

        await clock.AdvanceUntilAsync(() => true, _Short, AbortToken);

        clock.GetUtcNow().Should().Be(start);
    }

    [Fact]
    public async Task should_return_from_advance_until_when_async_continuation_sets_done_without_another_timer()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var done = false;
        var timerFired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var timer = clock.CreateTimer(
            _ => timerFired.TrySetResult(),
            state: null,
            _Short,
            Timeout.InfiniteTimeSpan
        );

        var work = Task.Run(
            async () =>
            {
                await timerFired.Task.WaitAsync(AbortToken);
                await Task.Delay(TimeSpan.FromMilliseconds(20), AbortToken); // real-wait: models an async continuation completing slightly after Advance returns
                done = true;
            },
            AbortToken
        );

        using var guard = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        guard.CancelAfter(TimeSpan.FromMilliseconds(250)); // real-wait: fails fast if AdvanceUntilAsync hangs waiting for a timer that never arrives

        await clock.AdvanceUntilAsync(() => done, _Short, guard.Token);
        await work.Bounded();

        done.Should().BeTrue();
    }

    [Fact]
    public async Task should_signal_timers_armed_or_rearmed_via_timer_change()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        await using var timer = clock.CreateTimer(
            _ => { },
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan
        );

        var watched = clock.WatchForTimer(_Long);
        timer.Change(_Long, Timeout.InfiniteTimeSpan).Should().BeTrue();

        watched.IsCompletedSuccessfully.Should().BeTrue();
        clock.TryTakeTimer(out var armedDue).Should().BeTrue();
        armedDue.Should().Be(_Long);

        // Disarming a timer with InfiniteTimeSpan must not record a new timer.
        var countBeforeDisarm = clock.TimersCreated;
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan).Should().BeTrue();
        clock.TimersCreated.Should().Be(countBeforeDisarm);
        clock.TryTakeTimer(out _).Should().BeFalse();
    }

    [Fact]
    public async Task should_record_zero_due_time_timer_before_reentrant_nested_timer()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        ITimer? nested = null;

        await using var outer = clock.CreateTimer(
            _ => nested = _Arm(clock, _Long),
            state: null,
            TimeSpan.Zero,
            Timeout.InfiniteTimeSpan
        );

        if (nested is not null)
        {
            await nested.DisposeAsync();
        }

        clock.TryTakeTimer(out var first).Should().BeTrue();
        clock.TryTakeTimer(out var second).Should().BeTrue();
        first.Should().Be(TimeSpan.Zero);
        second.Should().Be(_Long);
    }

    [Fact]
    public async Task should_not_record_phantom_zero_timer_when_change_to_zero_throws()
    {
        var clock = new TimerSignalingFakeTimeProvider();
        var fired = 0;
        await using var timer = clock.CreateTimer(_ => fired++, state: null, _Short, Timeout.InfiniteTimeSpan);

        clock.TryTakeTimer(out var initial).Should().BeTrue();
        initial.Should().Be(_Short);

        var watchedZero = clock.WatchForTimer(TimeSpan.Zero);
        var invalidChange = () => timer.Change(TimeSpan.Zero, TimeSpan.FromSeconds(-2));
        invalidChange.Should().Throw<ArgumentOutOfRangeException>();

        clock.Advance(_Short);

        fired.Should().Be(1, "the previously armed timer fires once");
        clock.TimersCreated.Should().Be(1, "a failed Change must not record a phantom timer");
        clock.TryTakeTimer(out _).Should().BeFalse();
        watchedZero.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_steal_subsequent_timer_after_wait_for_timer_times_out()
    {
        var clock = new TimerSignalingFakeTimeProvider { WaitTimeout = TimeSpan.FromMilliseconds(40) };

        var timedOut = () => clock.WaitForTimerAsync(AbortToken);
        await timedOut.Should().ThrowExactlyAsync<TimeoutException>();

        await using var next = _Arm(clock, _Long);
        clock.TryTakeTimer(out var taken).Should().BeTrue();
        taken.Should().Be(_Long);
    }

    [Fact]
    public async Task should_enforce_one_shared_deadline_when_unrelated_timers_keep_arriving()
    {
        var clock = new TimerSignalingFakeTimeProvider { WaitTimeout = TimeSpan.FromMilliseconds(80) };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        List<ITimer> created = [];

        var noise = Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    created.Add(_Arm(clock, _Short));
                    await Task.Delay(TimeSpan.FromMilliseconds(15), stop.Token); // real-wait: emits non-matching timers faster than WaitTimeout
                }
            },
            AbortToken
        );

        try
        {
            var wait = () => clock.WaitForTimerAsync(_Long, AbortToken);
            await wait.Should().ThrowExactlyAsync<TimeoutException>();
        }
        finally
        {
            await stop.CancelAsync();

            try
            {
                await noise;
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping the background noise emitter.
            }

            foreach (var timer in created)
            {
                await timer.DisposeAsync();
            }
        }
    }

    /// <summary>A delay on <paramref name="clock"/>: its timer exists when this returns, and it ends when the timer fires.</summary>
    private static async Task _DelayAsync(TimerSignalingFakeTimeProvider clock, TimeSpan dueTime)
    {
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var timer = clock.CreateTimer(
            _ => fired.TrySetResult(),
            state: null,
            dueTime,
            Timeout.InfiniteTimeSpan
        );
        await fired.Task;
    }

    private static ITimer _Arm(TimerSignalingFakeTimeProvider clock, TimeSpan dueTime)
    {
        return clock.CreateTimer(_ => { }, state: null, dueTime, Timeout.InfiniteTimeSpan);
    }
}
