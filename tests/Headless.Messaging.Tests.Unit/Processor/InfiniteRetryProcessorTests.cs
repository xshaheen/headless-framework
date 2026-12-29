// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Processor;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Processor;

public sealed class InfiniteRetryProcessorTests : TestBase
{
    [Fact]
    public async Task should_retry_with_exponential_backoff_after_processor_failures()
    {
        // given
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        await using var context = new ProcessingContext(provider, timeProvider, cancellation.Token);
        var inner = new SequenceProcessor(
            _ => Task.FromException(new InvalidOperationException("first failure")),
            _ => Task.FromException(new InvalidOperationException("second failure")),
            async _ =>
            {
                await cancellation.CancelAsync();
            }
        );
        var sut = new InfiniteRetryProcessor(inner, LoggerFactory);

        // when
        var run = sut.ProcessAsync(context);

        var firstDelay = await timeProvider.WaitForTimerAsync(AbortToken);
        timeProvider.Advance(firstDelay);

        var secondDelay = await timeProvider.WaitForTimerAsync(AbortToken);
        timeProvider.Advance(secondDelay);
        await run.Bounded();

        // then: each wait is the doubled base delay plus 0-25% jitter
        firstDelay.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
        firstDelay.Should().BeLessThan(TimeSpan.FromSeconds(1.25));
        secondDelay.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(2));
        secondDelay.Should().BeLessThan(TimeSpan.FromSeconds(2.5));
        inner.Calls.Should().Be(3);
    }

    [Fact]
    public async Task should_reset_backoff_after_successful_iteration()
    {
        // given
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        await using var context = new ProcessingContext(provider, timeProvider, cancellation.Token);
        var inner = new SequenceProcessor(
            _ => Task.FromException(new InvalidOperationException("first failure")),
            _ => Task.CompletedTask,
            _ => Task.FromException(new InvalidOperationException("second failure after recovery")),
            async _ =>
            {
                await cancellation.CancelAsync();
            }
        );
        var sut = new InfiniteRetryProcessor(inner, LoggerFactory);

        // when
        var run = sut.ProcessAsync(context);

        timeProvider.Advance(await timeProvider.WaitForTimerAsync(AbortToken));

        var secondFailureDelay = await timeProvider.WaitForTimerAsync(AbortToken);
        timeProvider.Advance(secondFailureDelay);
        await run.Bounded();

        // then: the post-recovery wait restarts from the initial 1s (plus 0-25% jitter)
        secondFailureDelay.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
        secondFailureDelay.Should().BeLessThan(TimeSpan.FromSeconds(1.25));
        inner.Calls.Should().Be(4);
    }

    [Fact]
    public async Task should_exit_when_context_is_cancelled_after_operation_canceled_exception()
    {
        // given
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        await using var context = new ProcessingContext(provider, timeProvider, cancellation.Token);
        var inner = new SequenceProcessor(async _ =>
        {
            await cancellation.CancelAsync();
            throw new OperationCanceledException(cancellation.Token);
        });
        var sut = new InfiniteRetryProcessor(inner, LoggerFactory);

        // when
        await sut.ProcessAsync(context).Bounded();

        // then
        inner.Calls.Should().Be(1);
        timeProvider.TimersCreated.Should().Be(0);
    }

    [Fact]
    public async Task should_back_off_after_a_cancellation_the_processor_raised_while_the_context_runs()
    {
        // given — a timeout inside the processor (not the host stopping) surfaces as OperationCanceledException.
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        await using var context = new ProcessingContext(provider, timeProvider, cancellation.Token);
        var inner = new SequenceProcessor(
            _ => Task.FromException(new OperationCanceledException("command timeout")),
            async _ =>
            {
                await cancellation.CancelAsync();
            }
        );
        var sut = new InfiniteRetryProcessor(inner, LoggerFactory);

        // when
        var run = sut.ProcessAsync(context);
        _ = await Task.WhenAny(timeProvider.WhenTimersCreated(1), run).Bounded();

        // then — it waits like any other failure instead of re-entering the processor at once.
        timeProvider
            .TimersCreated.Should()
            .Be(1, "a cancellation while the context runs is a failure to back off from");
        var delay = await timeProvider.WaitForTimerAsync(AbortToken);
        delay.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
        inner.Calls.Should().Be(1);

        timeProvider.Advance(delay);
        await run.Bounded();
        inner.Calls.Should().Be(2);
    }

    [Fact]
    public async Task should_exit_cleanly_when_context_cancels_during_backoff_wait()
    {
        // given
        await using var provider = new ServiceCollection().BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        var timeProvider = new TimerSignalingFakeTimeProvider();
        await using var context = new ProcessingContext(provider, timeProvider, cancellation.Token);
        var inner = new SequenceProcessor(_ => Task.FromException(new InvalidOperationException("transient error")));
        var sut = new InfiniteRetryProcessor(inner, LoggerFactory);

        // when
        var run = sut.ProcessAsync(context);
        _ = await timeProvider.WaitForTimerAsync(AbortToken);
        await cancellation.CancelAsync();

        // then: cancellation during retry backoff ends the loop without propagating OperationCanceledException
        await run.Bounded();
        inner.Calls.Should().Be(1);
    }

    private sealed class SequenceProcessor(params Func<ProcessingContext, Task>[] actions) : IProcessor
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task ProcessAsync(ProcessingContext context)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call > actions.Length)
            {
                throw new InvalidOperationException($"Unexpected processor call {call}.");
            }

            return actions[call - 1](context);
        }

        public override string ToString()
        {
            return nameof(SequenceProcessor);
        }
    }
}
