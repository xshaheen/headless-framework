// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Headless.UI;
using Microsoft.Extensions.Time.Testing;
using Tests.Threading;

namespace Tests.UI;

public sealed class DebounceExtensionsTests : TestBase
{
    [Fact]
    public void debounce_runs_action_once_after_interval_despite_rapid_calls()
    {
        // given
        var clock = new FakeTimeProvider();
        var count = 0;
        Action action = () => count++;
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock);

        // when — three rapid calls within the quiet window
        debounced();
        debounced();
        debounced();

        // then — nothing runs before the interval, then exactly one trailing execution
        count.Should().Be(0);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        count.Should().Be(1);
    }

    [Fact]
    public void debounce_does_not_run_before_interval_elapses()
    {
        // given
        var clock = new FakeTimeProvider();
        var count = 0;
        Action action = () => count++;
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock);

        // when
        debounced();
        clock.Advance(TimeSpan.FromMilliseconds(99));

        // then
        count.Should().Be(0);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        count.Should().Be(1);
    }

    [Fact]
    public void debounce_resets_the_interval_on_each_call()
    {
        // given
        var clock = new FakeTimeProvider();
        var count = 0;
        Action action = () => count++;
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock);

        // when — the second call before the window closes restarts the timer (prior schedule cancelled)
        debounced();
        clock.Advance(TimeSpan.FromMilliseconds(50));
        debounced();
        clock.Advance(TimeSpan.FromMilliseconds(50));

        // then — only 50ms have elapsed since the latest call, so nothing has run yet
        count.Should().Be(0);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        count.Should().Be(1);
    }

    [Fact]
    public void debounce_runs_again_after_a_second_quiet_period()
    {
        // given
        var clock = new FakeTimeProvider();
        var count = 0;
        Action action = () => count++;
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock);

        // when
        debounced();
        clock.Advance(TimeSpan.FromMilliseconds(100));
        debounced();
        clock.Advance(TimeSpan.FromMilliseconds(100));

        // then
        count.Should().Be(2);
    }

    [Fact]
    public void debounce_invokes_action_with_the_latest_arguments()
    {
        // given
        var clock = new FakeTimeProvider();
        var captured = 0;
        Action<int> action = x => captured = x;
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock);

        // when
        debounced(1);
        debounced(2);
        debounced(3);
        clock.Advance(TimeSpan.FromMilliseconds(100));

        // then — only the last call's argument is used
        captured.Should().Be(3);
    }

    [Fact]
    public void debounce_passes_all_arguments_for_multi_arg_overload()
    {
        // given
        var clock = new FakeTimeProvider();
        var sum = 0;
        Action<int, int, int> action = (a, b, c) => sum = a + b + c;
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock);

        // when
        debounced(2, 3, 5);
        clock.Advance(TimeSpan.FromMilliseconds(100));

        // then
        sum.Should().Be(10);
    }

    [Fact]
    public void debounce_routes_action_exception_to_the_on_error_handler()
    {
        // given — the wrapped action throws; the exception must be routed to onError, never out of the
        // thread-pool timer callback (where it would crash the process).
        var clock = new FakeTimeProvider();
        var boom = new InvalidOperationException("boom");
        Action action = () => throw boom;
        Exception? captured = null;
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock, onError: ex => captured = ex);

        // when
        debounced();
        var act = () => clock.Advance(TimeSpan.FromMilliseconds(100));

        // then — the callback does not propagate; onError receives the exception
        act.Should().NotThrow();
        captured.Should().BeSameAs(boom);
    }

    [Fact]
    public void debounce_swallows_action_exception_when_no_on_error_handler_is_supplied()
    {
        // given — without an onError handler a faulting action must be swallowed, not propagated out of the
        // timer callback onto the thread pool.
        var clock = new FakeTimeProvider();
        Action action = () => throw new InvalidOperationException("boom");
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock);

        // when
        debounced();
        var act = () => clock.Advance(TimeSpan.FromMilliseconds(100));

        // then
        act.Should().NotThrow();
    }

    [Fact]
    public void debounce_throws_when_interval_is_zero()
    {
        // given
        var action = () => { };

        // when
        var act = () => action.Debounce(TimeSpan.Zero);

        // then
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void debounce_throws_when_interval_is_negative()
    {
        // given
        var action = () => { };

        // when
        var act = () => action.Debounce(TimeSpan.FromMilliseconds(-1));

        // then
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void debounce_throws_when_action_is_null()
    {
        // given
        Action action = null!;

        // when
        var act = () => action.Debounce(TimeSpan.FromMilliseconds(100));

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void debounce_with_arguments_rejects_a_null_action()
    {
        // given
        var interval = TimeSpan.FromMilliseconds(100);

        // when
        var one = () => ((Action<int>)null!).Debounce(interval);
        var two = () => ((Action<int, int>)null!).Debounce(interval);
        var three = () => ((Action<int, int, int>)null!).Debounce(interval);
        var four = () => ((Action<int, int, int, int>)null!).Debounce(interval);

        // then — the timer callback would otherwise swallow the failure, and the action would silently never run
        one.Should().Throw<ArgumentNullException>();
        two.Should().Throw<ArgumentNullException>();
        three.Should().Throw<ArgumentNullException>();
        four.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void debounce_with_arguments_rejects_a_zero_interval()
    {
        // given
        Action<int> one = _ => { };
        Action<int, int> two = (_, _) => { };
        Action<int, int, int> three = (_, _, _) => { };
        Action<int, int, int, int> four = (_, _, _, _) => { };

        // when
        var debounceOne = () => one.Debounce(TimeSpan.Zero);
        var debounceTwo = () => two.Debounce(TimeSpan.Zero);
        var debounceThree = () => three.Debounce(TimeSpan.Zero);
        var debounceFour = () => four.Debounce(TimeSpan.Zero);

        // then
        debounceOne.Should().Throw<ArgumentOutOfRangeException>();
        debounceTwo.Should().Throw<ArgumentOutOfRangeException>();
        debounceThree.Should().Throw<ArgumentOutOfRangeException>();
        debounceFour.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void debounce_passes_the_latest_arguments_in_order_for_every_overload()
    {
        // given
        var clock = new FakeTimeProvider();
        var interval = TimeSpan.FromMilliseconds(100);
        var calls = new List<string>();
        Action<int, int> two = (a, b) => calls.Add($"{a}{b}");
        Action<int, int, int> three = (a, b, c) => calls.Add($"{a}{b}{c}");
        Action<int, int, int, int> four = (a, b, c, d) => calls.Add($"{a}{b}{c}{d}");
        var debouncedTwo = two.Debounce(interval, clock);
        var debouncedThree = three.Debounce(interval, clock);
        var debouncedFour = four.Debounce(interval, clock);

        // when
        debouncedTwo(9, 9);
        debouncedTwo(1, 2);
        debouncedThree(9, 9, 9);
        debouncedThree(1, 2, 3);
        debouncedFour(9, 9, 9, 9);
        debouncedFour(1, 2, 3, 4);
        clock.Advance(interval);

        // then
        calls.Should().BeEquivalentTo("12", "123", "1234");
    }

    [Fact]
    public void debounce_disposes_final_timer_after_callback_fires()
    {
        // given
        var clock = new LiveTimerCountingTimeProvider();
        var count = 0;
        Action action = () => count++;
        var debounced = action.Debounce(TimeSpan.FromMilliseconds(100), clock);

        // when
        debounced();
        clock.LiveTimers.Should().Be(1);
        clock.Advance(TimeSpan.FromMilliseconds(100));

        // then
        count.Should().Be(1);
        clock.LiveTimers.Should().Be(0);
    }

    [Fact]
    public void debounce_throws_upfront_when_interval_exceeds_timer_maximum()
    {
        // given
        Action action = () => { };
        Action<int> actionWithArg = _ => { };

        // when / then
        FluentActions.Invoking(() => action.Debounce(TimeSpan.MaxValue)).Should().Throw<ArgumentOutOfRangeException>();
        FluentActions
            .Invoking(() => actionWithArg.Debounce(TimeSpan.FromMilliseconds((double)uint.MaxValue)))
            .Should()
            .Throw<ArgumentOutOfRangeException>();
    }
}
