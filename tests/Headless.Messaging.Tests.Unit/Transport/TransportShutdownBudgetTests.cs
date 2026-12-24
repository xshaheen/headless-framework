// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.Transport;

public sealed class TransportShutdownBudgetTests : TestBase
{
    private static readonly TimeSpan _Timeout = TimeSpan.FromSeconds(10);

    private readonly TimerSignalingFakeTimeProvider _time = new();
    private readonly TaskCompletionSource _closing = _Signal();
    private readonly TaskCompletionSource<Exception> _lateFailure = new(
        TaskCreationOptions.RunContinuationsAsynchronously
    );

    [Fact]
    public async Task should_wait_only_for_what_the_drain_left_of_the_timeout()
    {
        // given: a drain that spent 7 of the 10 seconds
        var budget = new TransportShutdownBudget(_Timeout, _time);
        _time.Advance(TimeSpan.FromSeconds(7));
        var remainderArmed = _time.WatchForTimer(TimeSpan.FromSeconds(3));

        // when
        var close = budget.TryCloseAsync(() => _closing.Task, _lateFailure.SetResult);
        await remainderArmed.Bounded();
        _time.Advance(TimeSpan.FromSeconds(3));

        // then
        (await close.Bounded()).Should().BeFalse();
        _closing.SetResult();
    }

    [Fact]
    public async Task should_still_run_the_close_when_the_drain_spent_the_whole_timeout()
    {
        // given
        var closeStarted = _Signal();
        var budget = new TransportShutdownBudget(_Timeout, _time);
        _time.Advance(_Timeout);

        // when
        var closed = await budget
            .TryCloseAsync(
                () =>
                {
                    closeStarted.SetResult();
                    return _closing.Task;
                },
                _lateFailure.SetResult
            )
            .Bounded();

        // then
        closed.Should().BeFalse();
        await closeStarted.Task.Bounded();
        _closing.SetResult();
    }

    [Fact]
    public async Task should_not_block_the_caller_when_the_close_blocks_its_thread()
    {
        // given
        using var release = new ManualResetEventSlim();
        var budget = new TransportShutdownBudget(TimeSpan.Zero, _time);

        // when
        var closed = await budget
            .TryCloseAsync(
                () =>
                {
                    release.Wait(AbortToken);
                    _closing.SetResult();
                    return Task.CompletedTask;
                },
                _lateFailure.SetResult
            )
            .Bounded();

        // then: the close outlives the call and still finishes
        closed.Should().BeFalse();
        release.Set();
        await _closing.Task.Bounded();
    }

    [Fact]
    public async Task should_report_success_when_the_close_finishes_in_time()
    {
        // given
        var budget = new TransportShutdownBudget(_Timeout, _time);
        _closing.SetResult();

        // when
        var closed = await budget.TryCloseAsync(() => _closing.Task, _lateFailure.SetResult).Bounded();

        // then
        closed.Should().BeTrue();
    }

    [Fact]
    public async Task should_throw_the_failure_of_a_close_that_fails_in_time()
    {
        // given
        var budget = new TransportShutdownBudget(_Timeout, _time);

        // when
        var close = () =>
            budget.TryCloseAsync(
                () => Task.FromException(new TimeoutException("the broker's own timeout")),
                _lateFailure.SetResult
            );

        // then
        await close.Should().ThrowAsync<TimeoutException>().WithMessage("the broker's own timeout");
        _lateFailure.Task.IsCompleted.Should().BeFalse("the caller already saw the failure");
    }

    [Fact]
    public async Task should_report_the_failure_of_a_close_that_outlived_the_timeout()
    {
        // given
        var budget = new TransportShutdownBudget(TimeSpan.Zero, _time);
        (await budget.TryCloseAsync(() => _closing.Task, _lateFailure.SetResult).Bounded()).Should().BeFalse();
        var failure = new InvalidOperationException("connection lost");

        // when
        _closing.SetException(failure);

        // then
        (await _lateFailure.Task.Bounded()).Should().BeSameAs(failure);
    }

    [Fact]
    public async Task should_report_a_close_that_ends_in_cancellation_after_the_timeout()
    {
        // given: a client library whose own request timeout ends the close, which throws a cancellation
        var budget = new TransportShutdownBudget(TimeSpan.Zero, _time);
        var failure = new TaskCanceledException("the client library's own timeout");
        var closed = await budget
            .TryCloseAsync(
                async () =>
                {
                    await _closing.Task;
                    throw failure;
                },
                _lateFailure.SetResult
            )
            .Bounded();
        closed.Should().BeFalse();

        // when
        _closing.SetResult();

        // then
        (await _lateFailure.Task.Bounded()).Should().BeSameAs(failure);
    }

    private static TaskCompletionSource _Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
