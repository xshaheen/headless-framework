// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests.RequestReply;

/// <summary>
/// The reply listener host turns the listener's lifecycle into what a caller sees: a listener that never opens fails
/// the call as not sent, and a stop that overlaps the open closes the late listener instead of leaking it.
/// </summary>
public sealed class ReplyListenerHostTests : TestBase
{
    private readonly IReplyTransport _transport = Substitute.For<IReplyTransport>();
    private readonly PendingRequests _pending = new();
    private readonly ReplyListenerHost _host;

    public ReplyListenerHostTests()
    {
        _host = _CreateHost(_transport);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _host.DisposeAsync();
        _pending.Dispose();
        await base.DisposeAsyncCore();
    }

    private ReplyListenerHost _CreateHost(IReplyTransport? transport)
    {
        return new ReplyListenerHost(
            new ReplyDispatcher(
                _pending,
                new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
                NullLogger<ReplyDispatcher>.Instance
            ),
            _pending,
            new FakeTimeProvider(),
            NullLogger<ReplyListenerHost>.Instance,
            transport
        );
    }

    [Fact]
    public async Task should_refuse_a_call_at_once_when_the_transport_has_no_reply_channel()
    {
        // given — a host of a transport with no reply channel, which bootstrap refuses and so never starts
        await using var host = _CreateHost(transport: null);

        // when
        var wait = host.WaitForAddressAsync(AbortToken).AsTask();

        // then — refused before it waits, rather than after the request's timeout
        wait.IsFaulted.Should().BeTrue();
        var refused = () => wait;
        await refused.Should().ThrowAsync<RequestNotSentException>().WithMessage("*no reply channel*");
    }

    [Fact]
    public async Task should_fail_bootstrap_and_every_waiting_call_when_the_listener_cannot_open()
    {
        // given — the transport cannot open its listener
        var cause = new InvalidOperationException("broker down");
        _transport
            .OpenListenerAsync(
                Arg.Any<Func<TransportMessage, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => ValueTask.FromException<IReplyListener>(cause));

        // when
        var start = () => _host.StartAsync(AbortToken).AsTask();
        var wait = () => _host.WaitForAddressAsync(AbortToken).AsTask();

        // then — bootstrap sees the cause itself, and a call sees it as the reason the request was not sent
        (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(cause);
        var notSent = await wait.Should().ThrowAsync<RequestNotSentException>();
        notSent.Which.InnerException.Should().BeSameAs(cause);
        notSent.Which.Message.Should().NotContain("stopping");
    }

    [Fact]
    public async Task should_close_a_listener_that_opens_after_the_host_began_to_stop()
    {
        // given — the open is still in flight when shutdown begins
        var opening = new TaskCompletionSource<IReplyListener>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = Substitute.For<IReplyListener>();
        _transport
            .OpenListenerAsync(
                Arg.Any<Func<TransportMessage, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => new ValueTask<IReplyListener>(opening.Task));
        var start = _host.StartAsync(AbortToken).AsTask();

        // when
        _host.Quiesce();
        opening.SetResult(listener);
        await start.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then — the late listener is closed rather than kept, and a call learns the requester is stopping
        await listener.Received(1).DisposeAsync();
        _pending.IsClosed.Should().BeTrue();
        var wait = () => _host.WaitForAddressAsync(AbortToken).AsTask();
        await wait.Should().ThrowAsync<RequestNotSentException>().WithMessage("*requester is stopping*");
    }

    [Fact]
    public async Task should_bound_the_listener_close_by_the_backoff_clock_when_the_app_clock_is_frozen()
    {
        // given: a host resolved from the container, whose listener never finishes closing
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = Substitute.For<IReplyListener>();
        listener.DisposeAsync().Returns(_ => new ValueTask(closing.Task));
        _transport
            .OpenListenerAsync(
                Arg.Any<Func<TransportMessage, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => ValueTask.FromResult(listener));
        var backoffClock = new TimerSignalingFakeTimeProvider();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, backoffClock);
        await using var provider = services.BuildServiceProvider();
        var host = ActivatorUtilities.CreateInstance<ReplyListenerHost>(
            provider,
            _transport,
            new ReplyDispatcher(
                _pending,
                new JsonUtf8Serializer(Options.Create(new MessagingOptions())),
                NullLogger<ReplyDispatcher>.Instance
            ),
            _pending,
            NullLogger<ReplyListenerHost>.Instance
        );
        await host.StartAsync(AbortToken);

        // when
        var timeout = TimeSpan.FromSeconds(7);
        var budgetArmed = backoffClock.WatchForTimer(timeout);
        var stopping = host.StopAsync(timeout).AsTask();

        // then
        try
        {
            await budgetArmed.Bounded();
            backoffClock.Advance(timeout);
            await stopping.Bounded();
        }
        finally
        {
            closing.TrySetResult();
        }
    }

    [Fact]
    public async Task should_stop_without_error_when_the_listener_never_opened()
    {
        // when — stopped before, or without, a start
        var stop = () => _host.StopAsync(TimeSpan.FromSeconds(1)).AsTask();

        // then — nothing to close, nothing to fail, and the requester refuses new calls
        await stop.Should().NotThrowAsync();
        await _transport
            .DidNotReceive()
            .OpenListenerAsync(
                Arg.Any<Func<TransportMessage, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            );
        var wait = () => _host.WaitForAddressAsync(AbortToken).AsTask();
        await wait.Should().ThrowAsync<RequestNotSentException>().WithMessage("*requester is stopping*");
    }

    [Fact]
    public async Task should_release_tombstone_retention_timers_when_host_stops()
    {
        // given: a started host with one completed tombstone call and one still-pending call
        var listener = Substitute.For<IReplyListener>();
        _transport
            .OpenListenerAsync(
                Arg.Any<Func<TransportMessage, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => ValueTask.FromResult(listener));
        await _host.StartAsync(AbortToken);

        var clock = new CountingTimerProvider();
        var replied = new PendingRequest(
            "request-replied",
            typeof(PriceQuote),
            "pricing.quote",
            "1",
            TimeSpan.FromMinutes(10),
            clock
        );
        var waiting = new PendingRequest(
            "request-waiting",
            typeof(PriceQuote),
            "pricing.quote",
            "1",
            TimeSpan.FromMinutes(10),
            clock
        );
        _pending.TryRegister(replied, TimeSpan.FromMinutes(10), CancellationToken.None);
        _pending.TryRegister(waiting, TimeSpan.FromMinutes(10), CancellationToken.None);
        replied.TryClaimForReply().Should().BeTrue();
        replied.CompleteClaimed(
            new ReceivedReply(new PriceQuote(1m), new Dictionary<string, string?>(StringComparer.Ordinal), null, null)
        );
        clock.LiveTimers.Should().Be(2, "replied holds a tombstone timer and waiting holds a timeout timer");

        // when: the reply listener host stops and disposes the listener
        await _host.StopAsync(TimeSpan.FromSeconds(5));

        // then: the waiting call was aborted and no tombstone or timeout timers remain live
        await waiting.Awaiting(x => x.Outcome).Should().ThrowExactlyAsync<RequestAbortedException>();
        clock.LiveTimers.Should().Be(0, "no retention or timeout timer should outlive the stopped reply listener");
        _pending.TrackedCount.Should().Be(0);
    }

    [Fact]
    public async Task should_not_dispose_pending_before_in_flight_listener_close_completes_on_concurrent_stop()
    {
        // given: a started listener whose DisposeAsync blocks while draining in-flight replies
        var disposeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listener = Substitute.For<IReplyListener>();
        listener
            .DisposeAsync()
            .Returns(_ =>
            {
                disposeStarted.TrySetResult();
                return new ValueTask(finishDispose.Task);
            });
        _transport
            .OpenListenerAsync(
                Arg.Any<Func<TransportMessage, CancellationToken, ValueTask>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ => ValueTask.FromResult(listener));
        await _host.StartAsync(AbortToken);

        var clock = new CountingTimerProvider();
        var replied = new PendingRequest(
            "request-replied",
            typeof(PriceQuote),
            "pricing.quote",
            "1",
            TimeSpan.FromMinutes(10),
            clock
        );
        _pending.TryRegister(replied, TimeSpan.FromMinutes(10), CancellationToken.None);
        replied.TryClaimForReply().Should().BeTrue();
        replied.CompleteClaimed(
            new ReceivedReply(new PriceQuote(1m), new Dictionary<string, string?>(StringComparer.Ordinal), null, null)
        );

        // when: first StopAsync begins disposing the listener, and a second StopAsync arrives concurrently
        var firstStop = _host.StopAsync(TimeSpan.FromSeconds(5)).AsTask();
        await disposeStarted.Task.WaitAsync(AbortToken);

        var secondStop = _host.StopAsync(TimeSpan.FromSeconds(5)).AsTask();

        // then: second StopAsync waits for the listener close and does not clear _pending early
        secondStop.IsCompleted.Should().BeFalse();
        _pending.TrackedCount.Should().Be(1);

        finishDispose.TrySetResult();
        await Task.WhenAll(firstStop, secondStop).WaitAsync(AbortToken);

        _pending.TrackedCount.Should().Be(0);
        clock.LiveTimers.Should().Be(0);
        await listener.Received(1).DisposeAsync();
    }

    // create-timer: counts every live timeout and retention timer created through this provider
    private sealed class CountingTimerProvider : TimeProvider
    {
        private int _liveTimers;

        public int LiveTimers => Volatile.Read(ref _liveTimers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var inner = base.CreateTimer(static _ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Interlocked.Increment(ref _liveTimers);
            return new CountedTimer(inner, () => Interlocked.Decrement(ref _liveTimers));
        }

        private sealed class CountedTimer(ITimer inner, Action onDisposed) : ITimer
        {
            private int _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    onDisposed();
                }

                inner.Dispose();
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
