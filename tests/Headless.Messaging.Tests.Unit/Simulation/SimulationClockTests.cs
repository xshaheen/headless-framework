// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests.Simulation;

/// <summary>
/// The simulation clock reports when each wait armed on it is due, and a driver that moves time steps to the nearest
/// one; a reported due time that differs from when the timer actually fires leaves that driver stepping by zero forever.
/// </summary>
public sealed class SimulationClockTests : TestBase
{
    [Fact]
    public async Task should_fire_every_timer_when_stepped_to_its_reported_due_time_after_being_armed_during_advances()
    {
        // given: one thread keeps moving the clock while another arms timers, as a test's wait clock moves time while
        // the code under test arms waits
        const int timerCount = 2_000;
        var clock = new SimulationClock();
        var fired = 0;
        using var stopAdvancing = new CancellationTokenSource();
        var advancing = Task.Run(
            () =>
            {
                while (!stopAdvancing.IsCancellationRequested)
                {
                    clock.Advance(TimeSpan.FromTicks(1));
                }
            },
            AbortToken
        );

        var timers = new List<ITimer>(timerCount);
        for (var i = 0; i < timerCount; i++)
        {
            timers.Add(
                clock.CreateTimer(
                    _ => Interlocked.Increment(ref fired),
                    state: null,
                    TimeSpan.FromSeconds(1),
                    Timeout.InfiniteTimeSpan
                )
            );
        }

        await stopAdvancing.CancelAsync();
        await advancing;

        // when: time moves only to the nearest wait the clock reports, as the wait clock's pump moves it
        var steps = 0;
        for (var pending = clock.PendingWaitsArmedSince(0); pending.Count > 0 && steps < timerCount * 2; steps++)
        {
            clock.Advance(pending[0] > TimeSpan.Zero ? pending[0] : TimeSpan.Zero);
            pending = clock.PendingWaitsArmedSince(0);
        }

        // then
        Volatile.Read(ref fired).Should().Be(timerCount, "a timer is due exactly when the clock reports it due");
        clock.PendingWaitsArmedSince(0).Should().BeEmpty();

        foreach (var timer in timers)
        {
            timer.Dispose();
        }
    }

    [Fact]
    public void should_fire_a_periodic_timer_once_per_period_the_clock_moves_past()
    {
        // given
        var clock = new SimulationClock();
        var fired = 0;
        using var timer = clock.CreateTimer(
            _ => fired++,
            state: null,
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1)
        );

        // when
        clock.Advance(TimeSpan.FromSeconds(3));

        // then
        fired.Should().Be(3);
        clock.PendingWaitsArmedSince(0).Should().Equal(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void should_stop_reporting_a_timer_once_it_is_disposed_and_refuse_to_rearm_it()
    {
        // given
        var clock = new SimulationClock();
        var timer = clock.CreateTimer(_ => { }, state: null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);

        // when
        timer.Dispose();

        // then
        clock.PendingWaitsArmedSince(0).Should().BeEmpty();
        timer.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan).Should().BeFalse();
    }

    [Fact]
    public async Task should_wait_for_a_matching_timer_due_within_the_window_until_it_is_rearmed_past_it()
    {
        // given: a matching timer due inside the window, and one outside the match due sooner
        var clock = new SimulationClock();
        var watched = new object();
        await using var deadline = clock.CreateTimer(
            _ => { },
            watched,
            TimeSpan.FromSeconds(1),
            Timeout.InfiniteTimeSpan
        );
        await using var other = clock.CreateTimer(
            _ => { },
            state: null,
            TimeSpan.FromSeconds(0.5),
            Timeout.InfiniteTimeSpan
        );
        var clear = clock.WhenNoTimerDueWithinAsync(TimeSpan.FromSeconds(1), state => state == watched, AbortToken);
        clear.IsCompleted.Should().BeFalse("the watched timer is due within the window");

        // when: the code under test moves the timer past the window, as a renewal moves a loss deadline
        deadline.Change(TimeSpan.FromSeconds(27), Timeout.InfiniteTimeSpan);

        // then
        await clear.WaitAsync(PipelineHosts.Bound, AbortToken);
    }

    [Fact]
    public async Task should_stop_waiting_for_a_matching_timer_once_it_is_disposed()
    {
        // given
        var clock = new SimulationClock();
        var watched = new object();
        var deadline = clock.CreateTimer(_ => { }, watched, TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
        var clear = clock.WhenNoTimerDueWithinAsync(TimeSpan.FromSeconds(1), state => state == watched, AbortToken);
        clear.IsCompleted.Should().BeFalse("the watched timer is due within the window");

        // when: its owner releases it, as a released lease disposes its monitor's deadline
        deadline.Dispose();

        // then
        await clear.WaitAsync(PipelineHosts.Bound, AbortToken);
    }

    [Fact]
    public async Task should_list_pending_timers_nearest_first_with_their_state_and_the_order_they_were_armed_in()
    {
        // given
        var clock = new SimulationClock();
        var start = clock.GetUtcNow();
        var first = new object();
        var second = new object();
        await using var later = clock.CreateTimer(_ => { }, first, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        await using var sooner = clock.CreateTimer(_ => { }, second, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);

        // when: the first timer is re-armed, as a renewal moves a loss deadline
        later.Change(TimeSpan.FromSeconds(9), Timeout.InfiniteTimeSpan);

        // then
        var timers = clock.PendingTimers();
        timers.Select(static timer => timer.State).Should().Equal(second, first);
        timers.Select(static timer => timer.DueAt).Should().Equal(start.AddSeconds(2), start.AddSeconds(9));
        timers[1].ArmedAt.Should().BeGreaterThan(timers[0].ArmedAt, "re-arming takes a new place in the order");
    }

    [Fact]
    public async Task should_check_a_timer_condition_again_when_a_timer_is_armed_and_when_the_clock_moves()
    {
        // given: a condition that needs a timer armed, then the clock past a point
        var clock = new SimulationClock();
        var until = clock.GetUtcNow().AddSeconds(3);
        var reached = clock.WhenTimersAsync((now, timers) => timers.Count > 0 && now >= until, AbortToken);
        reached.IsCompleted.Should().BeFalse("no timer is armed yet");

        // when
        await using var timer = clock.CreateTimer(
            _ => { },
            state: null,
            TimeSpan.FromHours(1),
            Timeout.InfiniteTimeSpan
        );
        reached.IsCompleted.Should().BeFalse("the clock has not reached the point yet");
        clock.Advance(TimeSpan.FromSeconds(3));

        // then
        await reached.WaitAsync(PipelineHosts.Bound, AbortToken);
    }
}
