// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Threading;

public sealed class HeadlessTaskExtensionsTests : TestBase
{
    [Fact]
    public async Task should_complete_task_after_delay_when_delayed_async_is_called()
    {
        // given
        var fakeTime = new FakeTimeProvider();
        var delay = TimeSpan.FromMilliseconds(200);
        var actionExecuted = false;

        async Task action(CancellationToken _)
        {
            actionExecuted = true;

            await Task.CompletedTask;
        }

        // when: DelayedAsync arms its timer before it returns, so the clock can be advanced at once
        var task = Task.DelayedAsync(delay, action, timeProvider: fakeTime, cancellationToken: AbortToken);
        fakeTime.Advance(delay - TimeSpan.FromMilliseconds(1));

        // then: nothing has run 1 ms before the delay ends
        actionExecuted.Should().BeFalse();

        // when: the clock reaches the delay exactly
        fakeTime.Advance(TimeSpan.FromMilliseconds(1));
        await task.Bounded();

        // then
        actionExecuted.Should().BeTrue();
    }

    [Fact]
    public async Task should_run_the_action_when_no_time_provider_is_given()
    {
        // given
        var actionExecuted = false;

        // when
        await Task.DelayedAsync(
                TimeSpan.FromMilliseconds(1),
                _ =>
                {
                    actionExecuted = true;

                    return Task.CompletedTask;
                },
                cancellationToken: AbortToken
            )
            .Bounded();

        // then: the default clock is a running one, so the delay ends without anyone advancing it
        actionExecuted.Should().BeTrue();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public async Task should_throw_when_delay_is_not_positive(int milliseconds)
    {
        // given
        var delay = TimeSpan.FromMilliseconds(milliseconds);

        // when
        var action = async () => await Task.DelayedAsync(delay, _ => Task.CompletedTask, cancellationToken: AbortToken);

        // then
        await action.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void should_throw_to_the_caller_when_the_token_is_already_cancelled()
    {
        // given
        var cancelled = new CancellationToken(canceled: true);

        // when — the returned task is dropped, as a fire-and-forget caller does
        var act = () =>
        {
            _ = Task.DelayedAsync(TimeSpan.FromHours(1), _ => Task.CompletedTask, cancellationToken: cancelled);
        };

        // then — the call itself throws, so the caller learns that nothing was scheduled
        act.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public async Task should_throw_when_action_is_null()
    {
        // given
        var delay = TimeSpan.FromMilliseconds(100);

        // when
        var action = async () => await Task.DelayedAsync(delay, null!, cancellationToken: AbortToken);

        // then
        await action.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_cancel_when_token_cancelled_before_delay()
    {
        // given
        var delay = TimeSpan.FromMilliseconds(1000);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var action = async () => await Task.DelayedAsync(delay, _ => Task.CompletedTask, cancellationToken: cts.Token);

        // then
        await action.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_use_custom_time_provider()
    {
        // given
        var fakeTime = new FakeTimeProvider();
        var delay = TimeSpan.FromHours(1);
        var actionExecuted = false;

        async Task action(CancellationToken _)
        {
            actionExecuted = true;

            await Task.CompletedTask;
        }

        // when — DelayedAsync arms its timer on the provided clock before it returns, so the clock can be advanced
        var task = Task.DelayedAsync(delay, action, timeProvider: fakeTime, cancellationToken: AbortToken);

        // then - action should not execute before the delay elapses, not even a tick short of it
        actionExecuted.Should().BeFalse();
        fakeTime.Advance(delay - TimeSpan.FromMilliseconds(1));
        actionExecuted.Should().BeFalse();

        // advance time past the delay
        fakeTime.Advance(TimeSpan.FromMilliseconds(101));
        await task.Bounded();

        actionExecuted.Should().BeTrue();
    }

    [Fact]
    public async Task with_cancellation_returns_result_when_task_completes_before_cancellation()
    {
        // given
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var wrapped = tcs.Task.WithCancellation(cts.Token);

        // when
        tcs.SetResult(42);

        // then
        (await wrapped).Should().Be(42);
    }

    [Fact]
    public async Task with_cancellation_throws_when_token_cancels_before_task_completes()
    {
        // given
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var wrapped = tcs.Task.WithCancellation(cts.Token);

        // when
        await cts.CancelAsync();

        // then
        var act = async () => await wrapped;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task with_cancellation_non_generic_throws_when_token_cancels_before_task_completes()
    {
        // given
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var wrapped = tcs.Task.WithCancellation(cts.Token);

        // when
        await cts.CancelAsync();

        // then
        var act = async () => await wrapped;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task with_cancellation_returns_same_task_when_token_cannot_be_cancelled()
    {
        // given
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = tcs.Task;

        // when — a non-cancellable token short-circuits to the same task instance (no wrapper allocation)
        var wrapped = task.WithCancellation(CancellationToken.None);

        // then
        wrapped.Should().BeSameAs(task);
        tcs.SetResult(7);
        (await wrapped).Should().Be(7);
    }

    [Fact]
    public void with_cancellation_returns_the_completed_task_even_when_the_token_is_already_cancelled()
    {
        // given
        var cancelled = new CancellationToken(canceled: true);
        var completed = Task.FromResult(42);
        Task completedNonGeneric = Task.FromResult(42);

        // when
        var wrapped = completed.WithCancellation(cancelled);
        var wrappedNonGeneric = completedNonGeneric.WithCancellation(cancelled);

        // then — the work is done, so its result is not thrown away
        wrapped.Should().BeSameAs(completed);
        wrappedNonGeneric.Should().BeSameAs(completedNonGeneric);
    }

    [Fact]
    public async Task with_cancellation_observes_abandoned_task_fault_after_cancellation_wins()
    {
        await _AssertFaultIsObservedAsync(async fault =>
        {
            // given — continuations run inline, so the fault below is handled before SetException returns
            var tcs = new TaskCompletionSource<int>();
            using var cts = new CancellationTokenSource();
            var wrapped = tcs.Task.WithCancellation(cts.Token);

            // when — cancellation wins the race, abandoning the wrapped task, which faults afterwards
            await cts.CancelAsync();
            var act = async () => await wrapped;
            await act.Should().ThrowAsync<OperationCanceledException>();
            tcs.SetException(fault);
        });
    }

    [Fact]
    public async Task with_cancellation_non_generic_observes_abandoned_task_fault_after_cancellation_wins()
    {
        await _AssertFaultIsObservedAsync(async fault =>
        {
            // given
            var tcs = new TaskCompletionSource();
            using var cts = new CancellationTokenSource();
            var wrapped = tcs.Task.WithCancellation(cts.Token);

            // when
            await cts.CancelAsync();
            var act = async () => await wrapped;
            await act.Should().ThrowAsync<OperationCanceledException>();
            tcs.SetException(fault);
        });
    }

    [Fact]
    public async Task forget_observes_the_fault_of_a_task_that_already_failed()
    {
        await _AssertFaultIsObservedAsync(fault =>
        {
            Task.FromException(fault).Forget();

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task forget_observes_the_fault_of_a_task_that_fails_later()
    {
        await _AssertFaultIsObservedAsync(fault =>
        {
            var tcs = new TaskCompletionSource();
            tcs.Task.Forget();
            tcs.SetException(fault);

            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task should_never_exceed_max_concurrency_and_keep_input_order_when_when_all_bounded()
    {
        // given
        const int maxConcurrency = 3;
        var inFlight = 0;
        var peak = 0;
        var gates = Enumerable
            .Range(0, 10)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var started = new List<int>();

        var operations = Enumerable
            .Range(0, gates.Length)
            .Select(
                Func<Task<int>> (index) =>
                    async () =>
                    {
                        lock (started)
                        {
                            started.Add(index);
                        }

                        lock (started)
                        {
                            inFlight++;
                            peak = Math.Max(peak, inFlight);
                        }

                        await gates[index].Task.Bounded();

                        lock (started)
                        {
                            inFlight--;
                        }

                        return index * 10;
                    }
            )
            .ToList();

        // when
        var run = Task.WhenAllBoundedAsync(operations, maxConcurrency);

        // then — each operation up to the bound has started by the time the call returns, and no more: the rest wait
        // for a slot, which only a gate release frees
        lock (started)
        {
            started.Should().Equal(0, 1, 2);
        }

        // when — finish the operations in reverse so completion order differs from input order
        for (var i = gates.Length - 1; i >= 0; i--)
        {
            gates[i].TrySetResult();
        }

        var results = await run;

        // then
        results.Should().Equal([.. Enumerable.Range(0, gates.Length).Select(i => i * 10)]);
        peak.Should().BeLessThanOrEqualTo(maxConcurrency);
    }

    [Fact]
    public async Task should_run_every_operation_before_surfacing_first_failure_when_when_all_bounded()
    {
        // given
        var completed = 0;
        var operations = Enumerable
            .Range(0, 6)
            .Select(
                Func<Task<int>> (index) =>
                    async () =>
                    {
                        await Task.Yield();
                        Interlocked.Increment(ref completed);

                        if (index == 1)
                        {
                            throw new InvalidOperationException("slot failed");
                        }

                        return index;
                    }
            )
            .ToList();

        // when
        var act = async () => await Task.WhenAllBoundedAsync(operations, maxConcurrency: 2);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("slot failed");
        completed.Should().Be(6);
    }

    [Fact]
    public async Task should_return_empty_when_when_all_bounded_has_no_operations()
    {
        // when
        var results = await Task.WhenAllBoundedAsync(Array.Empty<Func<Task<int>>>(), maxConcurrency: 4);

        // then
        results.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task should_reject_a_non_positive_max_concurrency_when_when_all_bounded(int maxConcurrency)
    {
        // given
        Func<Task<int>>[] operations = [() => Task.FromResult(1)];

        // when
        var act = async () => await Task.WhenAllBoundedAsync(operations, maxConcurrency).Bounded();

        // then — a bound of zero would otherwise wait for a slot that never opens
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task should_start_every_operation_at_once_when_when_all_bounded_has_room_for_all(int maxConcurrency)
    {
        // given
        var gates = Enumerable
            .Range(0, 3)
            .Select(_ => new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        var started = 0;
        var operations = gates
            .Select(
                Func<Task<int>> (gate) =>
                    () =>
                    {
                        started++;

                        return gate.Task;
                    }
            )
            .ToList();

        // when
        var run = Task.WhenAllBoundedAsync(operations, maxConcurrency);
        var startedBeforeAnyFinished = started;

        for (var i = gates.Length - 1; i >= 0; i--)
        {
            gates[i].SetResult(i);
        }

        // then
        startedBeforeAnyFinished.Should().Be(3);
        (await run).Should().Equal(0, 1, 2);
    }

    /// <summary>
    /// Runs <paramref name="abandonTask"/>, which must leave a task that failed with the given exception unreferenced,
    /// and asserts that the runtime does not report that exception as unobserved.
    /// </summary>
    private static async Task _AssertFaultIsObservedAsync(Func<Exception, Task> abandonTask)
    {
        var abandoned = new InvalidOperationException("abandoned");
        var control = new InvalidOperationException("control");
        var unobserved = new ConcurrentQueue<Exception>();

        // The event is process-wide, so other tests may add faults here; only the two exceptions above are asserted.
        void collect(object? _, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var exception in e.Exception.InnerExceptions)
            {
                unobserved.Enqueue(exception);
            }
        }

        TaskScheduler.UnobservedTaskException += collect;

        try
        {
            // On the pool, without a test synchronization context, so continuations of a faulted task run inline.
            await Task.Run(() => abandonTask(abandoned), AbortToken);

            // The control is never observed. Its report proves that the collection below reached abandoned tasks.
            await Task.Run(
                () =>
                {
                    _ = Task.FromException(control);
                },
                AbortToken
            );

            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= collect;
        }

        unobserved.Should().Contain(control).And.NotContain(abandoned);
    }
}
