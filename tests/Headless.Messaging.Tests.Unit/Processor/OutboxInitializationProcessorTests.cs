// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Internal;
using Headless.Messaging.Processor;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Tests.Helpers;

namespace Tests.Processor;

/// <summary>
/// The outbox initialization processor retries every additional outbox whose database was down at startup until
/// it initializes, one outbox apart from another, and then idles until shutdown.
/// </summary>
public sealed class OutboxInitializationProcessorTests : TestBase
{
    private readonly TimerSignalingFakeTimeProvider _timeProvider = new(DateTimeOffset.UnixEpoch);
    private readonly CancellationTokenSource _stopping = new();
    private readonly OutboxInitializationProcessor _sut = new(NullLogger<OutboxInitializationProcessor>.Instance);

    protected override async ValueTask DisposeAsyncCore()
    {
        _stopping.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_retry_each_outbox_until_it_initializes_without_waiting_on_another()
    {
        // given — billing comes back on the second attempt; shipping stays down
        var billing = AdditionalOutboxDoubles.CreateOutbox("billing", initialized: false);
        billing
            .Initializer.InitializeAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new TimeoutException("billing is down")), Task.CompletedTask);
        var shipping = AdditionalOutboxDoubles.CreateOutbox("shipping", initialized: false);
        shipping
            .Initializer.InitializeAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new TimeoutException("shipping is down")));
        await using var context = _CreateContext(billing, shipping);

        // when
        var run = _sut.ProcessAsync(context);
        await _AdvanceUntilAsync(() => billing.IsInitialized);

        // then
        shipping.IsInitialized.Should().BeFalse();
        await billing.Initializer.Received(2).InitializeAsync(Arg.Any<CancellationToken>());
        await shipping.Initializer.Received().InitializeAsync(Arg.Any<CancellationToken>());
        await _StopAsync(run);
    }

    [Fact]
    public async Task should_idle_until_shutdown_when_every_outbox_is_initialized()
    {
        // given
        var billing = AdditionalOutboxDoubles.CreateOutbox("billing");
        await using var context = _CreateContext(billing);

        // when
        var run = _sut.ProcessAsync(context);
        _timeProvider.Advance(OutboxInitializationProcessor.MaxRetryDelay * 4);

        // then — only the attempt that initialized it
        await billing.Initializer.Received(1).InitializeAsync(Arg.Any<CancellationToken>());
        run.IsCompleted.Should().BeFalse();
        await _StopAsync(run);
    }

    [Fact]
    public async Task should_keep_retrying_and_initialize_sibling_when_one_outbox_throws_non_stopping_task_canceled_exception()
    {
        // given: broken times out with TaskCanceledException on its first attempt while the host keeps running
        var secondAttemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var broken = AdditionalOutboxDoubles.CreateOutbox("broken", initialized: false);
        broken
            .Initializer.InitializeAsync(Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromException(new TaskCanceledException("init timed out")),
                _ =>
                {
                    secondAttemptStarted.TrySetResult();
                    return Task.CompletedTask;
                }
            );
        var billing = AdditionalOutboxDoubles.CreateOutbox("billing", initialized: false);
        await using var context = _CreateContext(broken, billing);

        // when: the first retry pass runs
        var run = _sut.ProcessAsync(context);
        await _timeProvider.WaitForTimerAsync(AbortToken);
        _timeProvider.Advance(OutboxInitializationProcessor.MaxRetryDelay * 2);

        // wait for the second pass timer to arm (proving pass 1 finished without aborting and without spinning)
        var secondWait = _timeProvider.WaitForTimerAsync(AbortToken);
        if (await Task.WhenAny(run, secondWait) == run)
        {
            await run;
        }

        await secondWait;

        // then: billing initialized on pass 1, broken failed once and waits for pass 2
        billing.IsInitialized.Should().BeTrue();
        broken.IsInitialized.Should().BeFalse();
        await billing.Initializer.Received(1).InitializeAsync(Arg.Any<CancellationToken>());
        await broken.Initializer.Received(1).InitializeAsync(Arg.Any<CancellationToken>());

        // when: pass 2 runs
        _timeProvider.Advance(OutboxInitializationProcessor.MaxRetryDelay * 2);
        await secondAttemptStarted.Task.Bounded();
        await _StopAsync(run);

        // then: broken initialized on its second pass
        broken.IsInitialized.Should().BeTrue();
        await broken.Initializer.Received(2).InitializeAsync(Arg.Any<CancellationToken>());
    }

    private ProcessingContext _CreateContext(params MessagingOutbox[] secondaries)
    {
        var primary = AdditionalOutboxDoubles.CreateRelationalStorage("orders");
        var provider = new ServiceCollection()
            .AddSingleton(AdditionalOutboxDoubles.CreateOutboxes(primary, secondaries))
            .BuildServiceProvider();

        return new ProcessingContext(provider, _timeProvider, _stopping.Token);
    }

    // The processor arms its next retry wait only after an attempt ends, so time moves once that wait exists, by more
    // than the longest back-off so the wait fires.
    private async Task _AdvanceUntilAsync(Func<bool> condition)
    {
        while (!condition())
        {
            await _timeProvider.WaitForTimerAsync(TestContext.Current.CancellationToken);
            _timeProvider.Advance(OutboxInitializationProcessor.MaxRetryDelay * 2);
        }
    }

    private async Task _StopAsync(Task run)
    {
        await _stopping.CancelAsync();
        await run.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
    }
}
