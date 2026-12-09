// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.Messaging;
using Headless.Messaging.RabbitMq;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Headers = Headless.Messaging.Headers;

namespace Tests;

public sealed class RabbitMqBasicConsumerTests : TestBase
{
    private readonly IChannel _channel = Substitute.For<IChannel>();
    private readonly IServiceProvider _serviceProvider = new ServiceCollection().BuildServiceProvider();
    private readonly List<LogMessageEventArgs> _loggedEvents = [];

    protected override async ValueTask DisposeAsyncCore()
    {
        await _channel.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_log_and_not_nack_when_consume_fails_with_concurrent_processing(bool channelOpen)
    {
        var consumeFailed = _CreateSignal();
        var consumeCallCount = 0;
        _channel.IsOpen.Returns(channelOpen);

        using var consumer = _CreateConsumer(
            concurrent: 2,
            onMessage: (_, _) =>
            {
                consumeCallCount++;
                throw new InvalidOperationException("Simulated consumption error");
            },
            onLog: args => _RecordLog(args, consumeFailed)
        );

        await _DeliverAsync(consumer, 123ul);
        await _WaitForSignalAsync(consumeFailed.Task);

        // A failed callback requeues through basic.reject (when open), never basic.nack.
        consumeCallCount.Should().Be(1);
        await _channel.DidNotReceiveWithAnyArgs().BasicNackAsync(0ul, false, false, AbortToken);
        _loggedEvents.Should().ContainSingle();
        _loggedEvents[0].LogType.Should().Be(MqLogType.ConsumeError);
        _loggedEvents[0].Reason.Should().Contain("Error consuming message").And.Contain("Simulated consumption error");
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)2)]
    public async Task should_process_delivery_without_logging_when_consume_succeeds(byte concurrent)
    {
        var consumeCallCount = 0;

        using var consumer = _CreateConsumer(
            concurrent: concurrent,
            onMessage: (_, _) =>
            {
                consumeCallCount++;
                return Task.CompletedTask;
            }
        );

        await _DeliverAsync(consumer, 123ul);
        await _WaitForHandlersAsync(consumer);

        consumeCallCount.Should().Be(1);
        _loggedEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task should_log_instead_of_propagating_when_consume_fails_without_concurrent_processing()
    {
        using var consumer = _CreateConsumer(
            onMessage: (_, _) => throw new InvalidOperationException("Simulated consumption error")
        );

        var act = async () => await _DeliverAsync(consumer, 123ul);

        // The client's dispatcher would only log it, after the delivery was left unsettled.
        await act.Should().NotThrowAsync();
        await _WaitForHandlersAsync(consumer);
        _loggedEvents.Should().ContainSingle().Which.Reason.Should().Contain("Simulated consumption error");
    }

    [Fact]
    public async Task should_invoke_callback_on_message_delivery()
    {
        TransportMessage? receivedMessage = null;
        object? receivedSender = null;

        using var consumer = _CreateConsumer(
            onMessage: (msg, sender) =>
            {
                receivedMessage = msg;
                receivedSender = sender;
                return Task.CompletedTask;
            }
        );

        await _DeliverAsync(consumer, 42ul, _CreateProperties(("TestHeader", "TestValue"u8.ToArray())));
        await _WaitForHandlersAsync(consumer);

        receivedMessage.Should().NotBeNull();
        receivedMessage.Value.Headers["TestHeader"].Should().Be("TestValue");
        // The consumer identity is stamped by the messaging core once the delivery is routed, never by the transport.
        receivedMessage.Value.Headers.Should().NotContainKey(Headers.ConsumerIdentity);
        receivedSender.Should().Be(42ul);
    }

    [Theory]
    [InlineData("ByteHeader", "bytes", "TestValue")]
    [InlineData("IntHeader", "int", "123")]
    [InlineData("NullHeader", "null", null)]
    public async Task should_normalize_wire_header_values(string headerKey, string kind, string? expected)
    {
        TransportMessage? receivedMessage = null;
        object? wireValue = kind switch
        {
            "bytes" => "TestValue"u8.ToArray(),
            "int" => 123,
            _ => null,
        };

        using var consumer = _CreateConsumer(
            onMessage: (msg, _) =>
            {
                receivedMessage = msg;
                return Task.CompletedTask;
            }
        );

        await _DeliverAsync(consumer, properties: _CreateProperties((headerKey, wireValue)));
        await _WaitForHandlersAsync(consumer);

        receivedMessage!.Value.Headers[headerKey].Should().Be(expected);
    }

    [Fact]
    public async Task should_apply_custom_headers_builder()
    {
        TransportMessage? receivedMessage = null;

        using var consumer = _CreateConsumer(
            onMessage: (msg, _) =>
            {
                receivedMessage = msg;
                return Task.CompletedTask;
            },
            customHeadersBuilder: (_, _) => [new("CustomHeader", "CustomValue")]
        );

        await _DeliverAsync(consumer);
        await _WaitForHandlersAsync(consumer);

        receivedMessage!.Value.Headers["CustomHeader"].Should().Be("CustomValue");
    }

    [Fact]
    public async Task should_stamp_routing_key_as_transport_address_when_wire_and_builder_spoof_it()
    {
        TransportMessage? receivedMessage = null;

        using var consumer = _CreateConsumer(
            onMessage: (msg, _) =>
            {
                receivedMessage = msg;
                return Task.CompletedTask;
            },
            customHeadersBuilder: (_, _) => [new(Headers.TransportAddress, "builder-spoofed")]
        );

        await _DeliverAsync(
            consumer,
            properties: _CreateProperties((Headers.TransportAddress, "wire-spoofed"u8.ToArray())),
            routingKey: "orders.created"
        );
        await _WaitForHandlersAsync(consumer);

        receivedMessage.Should().NotBeNull();
        receivedMessage!.Value.Headers[Headers.TransportAddress].Should().Be("orders.created");
    }

    [Fact]
    public async Task should_requeue_without_terminal_reject_when_custom_headers_builder_throws()
    {
        _channel.IsOpen.Returns(true);

        using var consumer = _CreateConsumer(
            customHeadersBuilder: (_, _) => throw new InvalidOperationException("bad header builder")
        );

        await _DeliverAsync(consumer, 42ul);
        await _WaitForHandlersAsync(consumer);

        await _channel.Received(1).BasicRejectAsync(42ul, true, Arg.Any<CancellationToken>());
        await _channel.DidNotReceive().BasicRejectAsync(42ul, false, Arg.Any<CancellationToken>());
        _loggedEvents
            .Should()
            .ContainSingle(e => e.Reason != null && e.Reason.Contains("rejected for retry", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_ack_message_when_channel_open()
    {
        _channel.IsOpen.Returns(true);
        using var failures = new SettlementFailureRecorder();
        using var consumer = _CreateConsumer();
        await _DeliverAsync(consumer, 42ul);
        await _WaitForHandlersAsync(consumer);

        await consumer.BasicAck(42ul, AbortToken);

        await _channel.Received(1).BasicAckAsync(42ul, false, Arg.Any<CancellationToken>());
        failures.Measurements.Should().BeEmpty();
        _loggedEvents.Should().NotContain(e => e.LogType == MqLogType.SettlementFailed);
    }

    [Fact]
    public async Task should_warn_and_count_a_settlement_failure_when_acking_on_a_closed_channel()
    {
        _channel.IsOpen.Returns(false);
        using var failures = new SettlementFailureRecorder();
        using var consumer = _CreateConsumer();
        await _DeliverAsync(consumer, 42ul);
        await _WaitForHandlersAsync(consumer);

        var act = async () => await consumer.BasicAck(42ul, AbortToken);

        // The broker redelivers an unacked message once the channel is gone, so the ack is lost, not failed.
        await act.Should().NotThrowAsync();
        await _channel.DidNotReceiveWithAnyArgs().BasicAckAsync(0ul, false, AbortToken);
        _loggedEvents.Should().ContainSingle(e => e.LogType == MqLogType.SettlementFailed);
        failures
            .Measurements.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["messaging.system"] = "rabbitmq",
                    ["messaging.operation.name"] = "ack",
                    ["error.type"] = "channel_closed",
                }
            );
    }

    [Fact]
    public async Task should_reject_message_when_channel_open()
    {
        _channel.IsOpen.Returns(true);
        using var consumer = _CreateConsumer();
        await _DeliverAsync(consumer, 42ul);
        await _WaitForHandlersAsync(consumer);

        await consumer.BasicReject(42ul, AbortToken);

        await _channel.Received(1).BasicRejectAsync(42ul, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_reject_without_requeue_when_dead_lettering()
    {
        _channel.IsOpen.Returns(true);
        using var consumer = _CreateConsumer();
        await _DeliverAsync(consumer, 42ul);
        await _WaitForHandlersAsync(consumer);

        await consumer.BasicDeadLetter(42ul, AbortToken);

        // The queue's dead-letter exchange receives it, or the broker discards it when there is none.
        await _channel.Received(1).BasicRejectAsync(42ul, false, Arg.Any<CancellationToken>());
        await _channel.DidNotReceive().BasicRejectAsync(42ul, true, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_reject_or_dead_letter_when_channel_closed(bool deadLetter)
    {
        _channel.IsOpen.Returns(false);
        using var consumer = _CreateConsumer();
        await _DeliverAsync(consumer, 42ul);
        await _WaitForHandlersAsync(consumer);

        if (deadLetter)
        {
            await consumer.BasicDeadLetter(42ul, AbortToken);
        }
        else
        {
            await consumer.BasicReject(42ul, AbortToken);
        }

        await _channel.DidNotReceiveWithAnyArgs().BasicRejectAsync(0ul, false, AbortToken);
    }

    [Fact]
    public async Task should_log_consumer_registered_event()
    {
        using var consumer = _CreateConsumer();

        await consumer.HandleBasicConsumeOkAsync("consumer-tag-123", AbortToken);

        var logged = _loggedEvents.Should().ContainSingle().Subject;
        logged.LogType.Should().Be(MqLogType.ConsumerRegistered);
        logged.Reason.Should().Be("consumer-tag-123");
    }

    [Fact]
    public async Task should_log_consumer_unregistered_event()
    {
        using var consumer = _CreateConsumer();

        await consumer.HandleBasicCancelOkAsync("consumer-tag-456", AbortToken);

        var logged = _loggedEvents.Should().ContainSingle(e => e.LogType == MqLogType.ConsumerUnregistered).Subject;
        logged.Reason.Should().Be("consumer-tag-456");
    }

    [Fact]
    public async Task should_log_channel_shutdown_event()
    {
        using var consumer = _CreateConsumer();

        await consumer.HandleChannelShutdownAsync(
            _channel,
            new ShutdownEventArgs(ShutdownInitiator.Library, 320, "Connection closed")
        );

        var logged = _loggedEvents.Should().ContainSingle(e => e.LogType == MqLogType.ConsumerShutdown).Subject;
        logged.Reason.Should().Be("Connection closed");
    }

    [Fact]
    public async Task should_terminally_reject_null_headers_in_properties()
    {
        _channel.IsOpen.Returns(true);
        TransportMessage? receivedMessage = null;
        using var consumer = _CreateConsumer(
            onMessage: (msg, _) =>
            {
                receivedMessage = msg;
                return Task.CompletedTask;
            }
        );

        var properties = Substitute.For<IReadOnlyBasicProperties>();
        properties.Headers.Returns((IDictionary<string, object?>?)null);

        await _DeliverAsync(consumer, properties: properties);
        await _WaitForHandlersAsync(consumer);

        receivedMessage.Should().BeNull();
        await _channel.Received(1).BasicRejectAsync(1ul, false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void should_tolerate_a_second_dispose()
    {
        using var consumer = _CreateConsumer(concurrent: 1);

        consumer.Dispose();

        var act = consumer.Dispose;
        act.Should().NotThrow();
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)2)]
    public async Task should_terminally_reject_when_required_header_is_missing(byte concurrent)
    {
        _channel.IsOpen.Returns(true);
        var consumeFailed = _CreateSignal();
        var callbackInvoked = false;

        using var consumer = _CreateConsumer(
            concurrent: concurrent,
            onMessage: (_, _) =>
            {
                callbackInvoked = true;
                return Task.CompletedTask;
            },
            onLog: args => _RecordLog(args, consumeFailed),
            customHeadersBuilder: (_, _) => [new(Headers.MessageId, null!)]
        );

        await _DeliverAsync(consumer, 999ul);
        await _WaitForSignalAsync(consumeFailed.Task);
        await _WaitForHandlersAsync(consumer);

        // Malformed transport input is terminal and does not enter a requeue storm.
        callbackInvoked.Should().BeFalse();
        await _channel.Received(1).BasicRejectAsync(999ul, false, Arg.Any<CancellationToken>());
        _loggedEvents.Should().ContainSingle(e => e.LogType == MqLogType.ConsumeError);
        _loggedEvents[0].Reason.Should().Contain("terminally rejected").And.NotContain("Messaging header");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_release_semaphore_on_successful_settlement(bool reject)
    {
        _channel.IsOpen.Returns(true);
        using var consumer = _CreateConsumer();
        await _DeliverAsync(consumer, 1ul);
        await _DeliverAsync(consumer, 2ul);
        await _DeliverAsync(consumer, 3ul);
        await _WaitForHandlersAsync(consumer);

        // Multiple settlements should not block if the semaphore is released properly.
        for (var tag = 1ul; tag <= 3ul; tag++)
        {
            if (reject)
            {
                await consumer.BasicReject(tag, AbortToken);
            }
            else
            {
                await consumer.BasicAck(tag, AbortToken);
            }
        }

        if (reject)
        {
            await _channel.Received(3).BasicRejectAsync(Arg.Any<ulong>(), true, Arg.Any<CancellationToken>());
        }
        else
        {
            await _channel.Received(3).BasicAckAsync(Arg.Any<ulong>(), false, Arg.Any<CancellationToken>());
        }
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)2)]
    public async Task should_wait_for_running_handler_when_draining(byte concurrent)
    {
        var handlerStarted = _CreateSignal();
        var releaseHandler = _CreateSignal();
        using var consumer = _CreateConsumer(
            concurrent: concurrent,
            onMessage: async (_, _) =>
            {
                handlerStarted.TrySetResult();
                await releaseHandler.Task.Bounded();
            }
        );

        // The handler runs off the delivering call, so the test waits for it to start before draining.
#pragma warning disable CA2025 // False positive: the test awaits this delivery below, before the consumer is disposed.
        var delivery = _DeliverAsync(consumer);
#pragma warning restore CA2025
        await _WaitForSignalAsync(handlerStarted.Task);

        var drain = consumer.DrainAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        drain.IsCompleted.Should().BeFalse();
        consumer.InFlightCount.Should().Be(1);

        releaseHandler.TrySetResult();
        await drain.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await delivery.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        consumer.InFlightCount.Should().Be(0);
    }

    [Fact]
    public async Task should_time_out_draining_when_handler_outlives_the_budget()
    {
        var handlerStarted = _CreateSignal();
        var releaseHandler = _CreateSignal();
        using var consumer = _CreateConsumer(
            concurrent: 1,
            onMessage: async (_, _) =>
            {
                handlerStarted.TrySetResult();
                await releaseHandler.Task.Bounded();
            }
        );

        await _DeliverAsync(consumer);
        await _WaitForSignalAsync(handlerStarted.Task);

        var drain = async () => await consumer.DrainAsync(TimeSpan.FromMilliseconds(50), TimeProvider.System);

        await drain.Should().ThrowAsync<TimeoutException>();
        releaseHandler.TrySetResult();
    }

    [Fact]
    public async Task should_release_a_delivery_waiting_on_the_concurrency_limit_when_dispatching_stops()
    {
        // The only slot is held by a running handler, so the next delivery waits inside the client's dispatcher,
        // which a channel close waits on.
        var handlerStarted = _CreateSignal();
        var releaseHandler = _CreateSignal();
        var dispatched = 0;
        using var consumer = _CreateConsumer(
            concurrent: 1,
            onMessage: async (_, _) =>
            {
                Interlocked.Increment(ref dispatched);
                handlerStarted.TrySetResult();
                await releaseHandler.Task.Bounded();
            }
        );

        await _DeliverAsync(consumer, 1ul);
        await _WaitForSignalAsync(handlerStarted.Task);
#pragma warning disable CA2025 // False positive: the test awaits this delivery below, before the consumer is disposed.
        var waiting = _DeliverAsync(consumer, 2ul);
#pragma warning restore CA2025
        waiting.IsCompleted.Should().BeFalse();

        var drain = async () => await consumer.DrainAsync(TimeSpan.FromMilliseconds(50), TimeProvider.System);

        // The waiting delivery returns undispatched while the first handler is still running.
        await drain.Should().ThrowAsync<TimeoutException>();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        Volatile.Read(ref dispatched).Should().Be(1);
        releaseHandler.TrySetResult();
    }

    [Fact]
    public async Task should_release_a_delivery_waiting_on_the_concurrency_limit_when_disposed()
    {
        var handlerStarted = _CreateSignal();
        var releaseHandler = _CreateSignal();
        using var consumer = _CreateConsumer(
            concurrent: 1,
            onMessage: async (_, _) =>
            {
                handlerStarted.TrySetResult();
                await releaseHandler.Task.Bounded();
            }
        );

        await _DeliverAsync(consumer, 1ul);
        await _WaitForSignalAsync(handlerStarted.Task);
#pragma warning disable CA2025 // Fix makes the test worse: disposing while this delivery waits is the behavior under test.
        var waiting = _DeliverAsync(consumer, 2ul);
#pragma warning restore CA2025

        consumer.Dispose();

        await waiting.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        releaseHandler.TrySetResult();
    }

    [Fact]
    public async Task should_release_the_dispatcher_when_dispatching_stops_while_a_sequential_handler_hangs()
    {
        // A sequential consumer whose handler never finishes, and the next delivery behind it. Closing the channel
        // waits for the client's dispatcher, so neither delivering call may stay inside it once dispatching stops.
        var handlerStarted = _CreateSignal();
        var releaseHandler = _CreateSignal();
        var dispatched = 0;
        using var consumer = _CreateConsumer(
            onMessage: async (_, _) =>
            {
                Interlocked.Increment(ref dispatched);
                handlerStarted.TrySetResult();
                await releaseHandler.Task.Bounded();
            }
        );

#pragma warning disable CA2025 // False positive: the test awaits both deliveries below, before the consumer is disposed.
        var first = _DeliverAsync(consumer, 1ul);
        await _WaitForSignalAsync(handlerStarted.Task);
        var second = _DeliverAsync(consumer, 2ul);
#pragma warning restore CA2025

        var drain = async () => await consumer.DrainAsync(TimeSpan.FromMilliseconds(50), TimeProvider.System);

        await drain.Should().ThrowAsync<TimeoutException>();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        Volatile.Read(ref dispatched).Should().Be(1);
        consumer.InFlightCount.Should().Be(1);
        releaseHandler.TrySetResult();
    }

    [Fact]
    public async Task should_release_the_dispatcher_when_disposed_while_a_sequential_handler_hangs()
    {
        var handlerStarted = _CreateSignal();
        var releaseHandler = _CreateSignal();
        var dispatched = 0;
        using var consumer = _CreateConsumer(
            onMessage: async (_, _) =>
            {
                Interlocked.Increment(ref dispatched);
                handlerStarted.TrySetResult();
                await releaseHandler.Task.Bounded();
            }
        );

#pragma warning disable CA2025 // Fix makes the test worse: disposing while these deliveries are pending is the behavior under test.
        var first = _DeliverAsync(consumer, 1ul);
        await _WaitForSignalAsync(handlerStarted.Task);
        var second = _DeliverAsync(consumer, 2ul);
#pragma warning restore CA2025

        consumer.Dispose();

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        Volatile.Read(ref dispatched).Should().Be(1);
        releaseHandler.TrySetResult();
    }

    [Fact]
    public async Task should_run_deliveries_one_at_a_time_in_arrival_order_when_concurrent_is_zero()
    {
        const int deliveries = 3;
        var started = Enumerable.Range(0, deliveries).Select(_ => _CreateSignal()).ToArray();
        var release = Enumerable.Range(0, deliveries).Select(_ => _CreateSignal()).ToArray();
        var events = new ConcurrentQueue<string>();
        using var consumer = _CreateConsumer(
            onMessage: async (_, tag) =>
            {
                var index = (int)(ulong)tag! - 1;
                events.Enqueue($"start {index + 1}");
                started[index].TrySetResult();
                await release[index].Task.Bounded();
                events.Enqueue($"end {index + 1}");
            }
        );

        var dispatcher = Task.Run(
            async () =>
            {
                for (var tag = 1ul; tag <= deliveries; tag++)
                {
                    await _DeliverAsync(consumer, tag);
                }
            },
            AbortToken
        );

        for (var index = 0; index < deliveries; index++)
        {
            await _WaitForSignalAsync(started[index].Task);
            release[index].TrySetResult();
        }

        await dispatcher.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await consumer.DrainAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        // No handler starts before the one ahead of it has finished.
        events.Should().Equal("start 1", "end 1", "start 2", "end 2", "start 3", "end 3");
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)2)]
    public async Task should_not_dispatch_deliveries_after_dispatching_stops(byte concurrent)
    {
        var callbackInvoked = false;
        using var consumer = _CreateConsumer(
            concurrent: concurrent,
            onMessage: (_, _) =>
            {
                callbackInvoked = true;
                return Task.CompletedTask;
            }
        );
        await consumer.DrainAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

        await _DeliverAsync(consumer, 7ul);

        // Left unacknowledged, so the broker requeues it when the channel closes.
        callbackInvoked.Should().BeFalse();
        consumer.InFlightCount.Should().Be(0);
        await _channel.DidNotReceiveWithAnyArgs().BasicAckAsync(0ul, false, AbortToken);
        await _channel.DidNotReceiveWithAnyArgs().BasicRejectAsync(0ul, false, AbortToken);
    }

    [Fact]
    public async Task should_send_one_settlement_when_a_delivery_is_settled_again()
    {
        _channel.IsOpen.Returns(true);
        using var consumer = _CreateConsumer();
        await _DeliverAsync(consumer, 7ul);
        await _WaitForHandlersAsync(consumer);
        await consumer.BasicAck(7ul, AbortToken);

        // A tag the broker no longer knows closes the channel with PRECONDITION_FAILED if it is sent again.
        await consumer.BasicAck(7ul, AbortToken);
        await consumer.BasicReject(7ul, AbortToken);
        await consumer.BasicDeadLetter(7ul, AbortToken);

        await _channel.Received(1).BasicAckAsync(7ul, false, Arg.Any<CancellationToken>());
        await _channel.DidNotReceiveWithAnyArgs().BasicRejectAsync(0ul, false, AbortToken);
    }

    [Fact]
    public async Task should_not_settle_a_delivery_tag_this_consumer_never_handed_out()
    {
        _channel.IsOpen.Returns(true);
        using var consumer = _CreateConsumer();

        await consumer.BasicAck(99ul, AbortToken);
        await consumer.BasicReject(99ul, AbortToken);

        await _channel.DidNotReceiveWithAnyArgs().BasicAckAsync(0ul, false, AbortToken);
        await _channel.DidNotReceiveWithAnyArgs().BasicRejectAsync(0ul, false, AbortToken);
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)2)]
    public async Task should_requeue_the_delivery_when_the_callback_throws(byte concurrent)
    {
        _channel.IsOpen.Returns(true);
        var consumeFailed = _CreateSignal();
        using var consumer = _CreateConsumer(
            concurrent: concurrent,
            onMessage: (_, _) => throw new InvalidOperationException("Simulated consumption error"),
            onLog: args => _RecordLog(args, consumeFailed)
        );

        await _DeliverAsync(consumer, 11ul);
        await _WaitForSignalAsync(consumeFailed.Task);
        await _WaitForHandlersAsync(consumer);

        // Nothing else settles it, so an unsettled delivery would hold its prefetch slot for good.
        await _channel.Received(1).BasicRejectAsync(11ul, true, Arg.Any<CancellationToken>());
        _loggedEvents.Should().ContainSingle().Which.LogType.Should().Be(MqLogType.ConsumeError);
    }

    [Fact]
    public async Task should_not_requeue_the_delivery_when_the_callback_settled_it_before_throwing()
    {
        _channel.IsOpen.Returns(true);
        RabbitMqBasicConsumer? consumer = null;
        using var created = consumer = _CreateConsumer(
            onMessage: async (_, tag) =>
            {
                await consumer!.BasicAck((ulong)tag!, AbortToken);
                throw new InvalidOperationException("failed after the commit");
            }
        );

        await _DeliverAsync(created, 12ul);
        await _WaitForHandlersAsync(created);

        await _channel.Received(1).BasicAckAsync(12ul, false, Arg.Any<CancellationToken>());
        await _channel.DidNotReceiveWithAnyArgs().BasicRejectAsync(0ul, false, AbortToken);
    }

    private RabbitMqBasicConsumer _CreateConsumer(
        byte concurrent = 0,
        Func<TransportMessage, object?, Task>? onMessage = null,
        Action<LogMessageEventArgs>? onLog = null,
        Func<BasicDeliverEventArgs, IServiceProvider, List<KeyValuePair<string, string>>>? customHeadersBuilder = null
    ) =>
        new(
            _channel,
            concurrent,
            onMessage ?? ((_, _) => Task.CompletedTask),
            onLog ?? _loggedEvents.Add,
            customHeadersBuilder,
            _serviceProvider
        );

    private static TaskCompletionSource _CreateSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static IReadOnlyBasicProperties _CreateProperties(params (string Key, object? Value)[] extraHeaders)
    {
        var headers = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "msg-1"u8.ToArray(),
            [Headers.MessageName] = "TestEvent"u8.ToArray(),
        };

        foreach (var (key, value) in extraHeaders)
        {
            headers[key] = value;
        }

        var properties = Substitute.For<IReadOnlyBasicProperties>();
        properties.Headers.Returns(headers);
        return properties;
    }

    private void _RecordLog(LogMessageEventArgs args, TaskCompletionSource signal)
    {
        _loggedEvents.Add(args);
        signal.TrySetResult();
    }

    private static Task _WaitForSignalAsync(Task signal) => signal.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

    // Handlers run after the delivering call returns, so a test that asserts on what a handler did waits for it first.
    private static Task _WaitForHandlersAsync(RabbitMqBasicConsumer consumer) =>
        consumer.DrainAsync(TimeSpan.FromSeconds(5), TimeProvider.System);

    private static Task _DeliverAsync(
        RabbitMqBasicConsumer consumer,
        ulong deliveryTag = 1ul,
        IReadOnlyBasicProperties? properties = null,
        string routingKey = "routingKey",
        byte[]? body = null,
        CancellationToken? cancellationToken = null
    ) =>
        consumer.HandleBasicDeliverAsync(
            "consumerTag",
            deliveryTag,
            false,
            "exchange",
            routingKey,
            properties ?? _CreateProperties(),
            body ?? "body"u8.ToArray(),
            cancellationToken ?? AbortToken
        );

    /// <summary>
    /// Captures settlement-failure measurements recorded on the creating test's async flow only, so failures that
    /// tests running in parallel record on the shared meter do not leak into the assertion.
    /// </summary>
    private sealed class SettlementFailureRecorder : IDisposable
    {
        private static readonly AsyncLocal<SettlementFailureRecorder?> _Current = new();
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<Dictionary<string, object?>> _measurements = new();

        public SettlementFailureRecorder()
        {
            _Current.Value = this;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (
                    string.Equals(instrument.Meter.Name, "Headless.Messaging", StringComparison.Ordinal)
                    && string.Equals(
                        instrument.Name,
                        "headless.messaging.settlement.failures",
                        StringComparison.Ordinal
                    )
                )
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>(
                (_, value, tags, _) =>
                {
                    if (!ReferenceEquals(_Current.Value, this))
                    {
                        return;
                    }

                    var tagMap = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var tag in tags)
                    {
                        tagMap[tag.Key] = tag.Value;
                    }

                    for (var i = 0; i < value; i++)
                    {
                        _measurements.Enqueue(tagMap);
                    }
                }
            );
            _listener.Start();
        }

        public IReadOnlyCollection<Dictionary<string, object?>> Measurements => [.. _measurements];

        public void Dispose()
        {
            _listener.Dispose();
            _Current.Value = null;
        }
    }
}
