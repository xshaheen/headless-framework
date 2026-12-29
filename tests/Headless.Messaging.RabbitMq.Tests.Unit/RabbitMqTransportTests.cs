// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.RabbitMq;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

public sealed class RabbitMqTransportTests : TestBase
{
    private readonly ILogger<RabbitMqTransport> _logger;
    private readonly IConnectionChannelPool _pool;
    private readonly IChannel _channel;

    public RabbitMqTransportTests()
    {
        _logger = NullLogger<RabbitMqTransport>.Instance;
        _pool = Substitute.For<IConnectionChannelPool>();
        _channel = Substitute.For<IChannel>();

        _pool.Exchange.Returns("test.exchange");
        _pool.HostAddress.Returns("localhost:5672");
        _pool.MaxMessageBodySize.Returns(ConnectionFactory.DefaultMaxInboundMessageBodySize);
        _pool.PublishConfirms.Returns(true);
        _pool.Rent(Arg.Any<CancellationToken>()).Returns(_channel);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _channel.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_return_failed_result_without_sending_when_sending_after_dispose()
    {
        var transport = _CreateTransport();
        await transport.DisposeAsync();

        var result = await transport.SendAsync(_CreateMessage("orders"), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<ObjectDisposedException>();
        await _pool.DidNotReceiveWithAnyArgs().Rent(AbortToken);
    }

    [Fact]
    public async Task should_have_correct_broker_address()
    {
        await using var transport = _CreateTransport();

        transport.BrokerAddress.Name.Should().Be("rabbitmq");
        transport.BrokerAddress.Endpoint.Should().Be("localhost:5672");
    }

    [Fact]
    public async Task should_propagate_cancellation_before_renting_channel()
    {
        await using var transport = _CreateTransport();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = async () => _ = await transport.SendAsync(_CreateMessage(), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await _pool.DidNotReceiveWithAnyArgs().Rent(AbortToken);
        _pool.DidNotReceiveWithAnyArgs().Return(default!);
    }

    [Fact]
    public async Task should_publish_message_and_return_channel_to_pool()
    {
        await using var transport = _CreateTransport();

        var result = await transport.SendAsync(_CreateMessage(), AbortToken);

        result.Succeeded.Should().BeTrue();
        var (exchange, routingKey, mandatory, properties, _) = _SinglePublishedCall();
        exchange.Should().Be("test.exchange.bus");
        routingKey.Should().Be("bus.TestMessage");
        mandatory.Should().BeFalse();
        properties.MessageId.Should().Be("msg-123");
        properties.DeliveryMode.Should().Be(DeliveryModes.Persistent);
        _pool.Received(1).Return(_channel);
    }

    [Fact]
    public async Task should_fail_without_publishing_when_the_body_is_larger_than_a_consumer_can_receive()
    {
        _pool.MaxMessageBodySize.Returns(4u);
        await using var transport = _CreateTransport();

        var atLimit = await transport.SendAsync(
            _CreateMessage(messageId: "msg-at-limit", body: "1234"u8.ToArray()),
            AbortToken
        );
        var overLimit = await transport.SendAsync(
            _CreateMessage(messageId: "msg-over-limit", body: "12345"u8.ToArray()),
            AbortToken
        );

        // The broker would keep the larger body, and the consumer's client would close its connection on it.
        atLimit.Succeeded.Should().BeTrue();
        overLimit.Succeeded.Should().BeFalse();
        overLimit.IsPermanent.Should().BeTrue("resending the same body cannot succeed");
        overLimit.Exception.Should().BeOfType<MessageSendFailedException>();
        overLimit.Exception!.Message.Should().Contain("ClaimCheck(");
        await _pool.ReceivedWithAnyArgs(1).Rent(AbortToken);
        _ = _SinglePublishedCall();
    }

    [Theory]
    [InlineData("2026-10-15T12:01:30.0000000+00:00", "90000")] // 90s remaining -> remaining ms
    [InlineData("2026-10-15T12:00:00.0005000+00:00", "1")] // sub-ms remainder rounds up so RabbitMQ does not drop at once
    [InlineData("2026-12-04T05:02:47.2950000+00:00", "4294967295")] // exact uint.MaxValue ms ceiling
    [InlineData("2026-12-04T05:02:47.2960000+00:00", null)] // above RabbitMQ's 2^32 - 1 ms cap -> consumer enforces deadline
    [InlineData(null, null)] // absent
    [InlineData("not-a-date", null)] // unreadable
    [InlineData("2026-10-15T11:59:00.0000000+00:00", null)] // already passed
    public async Task should_set_expiration_from_delivery_deadline(string? deliverBy, string? expectedExpiration)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        await using var transport = _CreateTransport(timeProvider: clock);
        var message = deliverBy is null
            ? _CreateMessage()
            : _CreateMessage(extraHeaders: [(MessagingHeaders.DeliverBy, deliverBy)]);

        var result = await transport.SendAsync(message, AbortToken);

        result.Succeeded.Should().BeTrue();
        _SinglePublishedCall().Properties.Expiration.Should().Be(expectedExpiration);
    }

    [Fact]
    public async Task should_set_expiration_from_a_queue_request_reply_deadline()
    {
        // given — a request nobody answers in time should leave the broker rather than wait for a responder to drop it
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        await using var transport = _CreateTransport(MessageLane.Queue, clock);
        var message = _CreateMessage(
            extraHeaders:
            [
                (MessagingHeaders.ReplyTo, "reply-address"),
                (MessagingHeaders.RequestDeadline, "2026-10-15T12:00:20.0000000+00:00"),
            ]
        );

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        _SinglePublishedCall().Properties.Expiration.Should().Be("20000");
    }

    [Theory]
    [InlineData(MessagingHeaders.DeliverBy, false)]
    [InlineData(MessagingHeaders.RequestDeadline, true)]
    public async Task should_send_no_expiration_when_dead_lettering_is_on(string deadlineHeader, bool isRequest)
    {
        // given — a broker-expired message would dead-letter into a queue nothing reads, so the consumer drops it instead
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 15, 12, 0, 0, TimeSpan.Zero));
        await using var transport = _CreateTransport(MessageLane.Queue, clock, deadLettering: true);
        (string Key, string? Value)[] headers = isRequest
            ? [(deadlineHeader, "2026-10-15T12:00:20.0000000+00:00"), (MessagingHeaders.ReplyTo, "reply-address")]
            : [(deadlineHeader, "2026-10-15T12:00:20.0000000+00:00")];

        // when
        var result = await transport.SendAsync(_CreateMessage(extraHeaders: headers), AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        _SinglePublishedCall().Properties.Expiration.Should().BeNull();
    }

    [Fact]
    public async Task should_return_failed_result_with_inner_exception_and_return_channel_on_publish_error()
    {
        await using var transport = _CreateTransport();
        var expectedException = new InvalidOperationException("Publish failed");
        _FailPublishWith(expectedException);

        var result = await transport.SendAsync(_CreateMessage(), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<MessageSendFailedException>();
        result.Exception!.InnerException.Should().BeSameAs(expectedException);
        _pool.Received(1).Return(_channel);
    }

    [Fact]
    public async Task should_dispose_channel_when_already_closed_exception()
    {
        await using var transport = _CreateTransport();
        _channel.IsOpen.Returns(true);
        _FailPublishWith(
            new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 0, "Connection closed"))
        );

        var result = await transport.SendAsync(_CreateMessage(), AbortToken);

        result.Succeeded.Should().BeFalse();
        await _channel.Received(1).DisposeAsync();
        _pool.Received(1).Return(_channel);
    }

    [Fact]
    public async Task should_include_headers_in_published_message()
    {
        await using var transport = _CreateTransport();

        await transport.SendAsync(_CreateMessage(extraHeaders: [("CustomHeader", "CustomValue")]), AbortToken);

        _SinglePublishedCall().Properties.Headers.Should().Contain("CustomHeader", "CustomValue");
    }

    [Theory]
    [InlineData("invalid message name", "*Message name must contain only alphanumeric characters*")]
    [InlineData("", "*")]
    public async Task should_reject_invalid_or_empty_topic_name_before_renting_channel(
        string topicName,
        string expectedMessage
    )
    {
        await using var transport = _CreateTransport();
        var message = _CreateMessage(topicName);

        var act = async () => _ = await transport.SendAsync(message, AbortToken);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage(expectedMessage);
        await _pool.DidNotReceiveWithAnyArgs().Rent(AbortToken);
    }

    [Fact]
    public async Task should_reject_topic_name_exceeding_max_length()
    {
        await using var transport = _CreateTransport();
        var message = _CreateMessage(new string('a', 256));

        var act = async () => _ = await transport.SendAsync(message, AbortToken);

        await act.Should()
            .ThrowAsync<ArgumentOutOfRangeException>()
            .WithMessage("*Message name must not exceed 255 characters*");
        await _pool.DidNotReceiveWithAnyArgs().Rent(AbortToken);
    }

    [Fact]
    public async Task should_dispose_async_without_exception()
    {
        var transport = _CreateTransport();

        await transport.DisposeAsync();
    }

    [Fact]
    public async Task should_use_correct_exchange_from_pool()
    {
        _pool.Exchange.Returns("custom.exchange");
        await using var transport = _CreateTransport();

        await transport.SendAsync(_CreateMessage(), AbortToken);

        _SinglePublishedCall().Exchange.Should().Be("custom.exchange.bus");
    }

    [Fact]
    public async Task should_include_message_body_in_publish()
    {
        await using var transport = _CreateTransport();
        var expectedBody = "test-message-body"u8.ToArray();

        await transport.SendAsync(_CreateMessage(body: expectedBody), AbortToken);

        _SinglePublishedCall().Body.ToArray().Should().Equal(expectedBody);
    }

    [Fact]
    public async Task should_ensure_queue_before_publishing_mandatory_queue_lane_message()
    {
        await using var transport = _CreateTransport(MessageLane.Queue);

        var result = await transport.SendAsync(_CreateMessage("orders"), AbortToken);

        result.Succeeded.Should().BeTrue();
        Received.InOrder(() =>
        {
            _ = _pool.EnsureQueueForPublishAsync("orders", AbortToken);
            _ = _pool.Rent(AbortToken);
            _ = _channel.BasicPublishAsync(
                "test.exchange.queue",
                "queue.orders",
                true,
                Arg.Any<BasicProperties>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                AbortToken
            );
        });
    }

    [Fact]
    public async Task should_not_ensure_any_queue_for_bus_lane_message()
    {
        await using var transport = _CreateTransport(MessageLane.Bus);

        await transport.SendAsync(_CreateMessage("orders"), AbortToken);

        await _pool.DidNotReceiveWithAnyArgs().EnsureQueueForPublishAsync(string.Empty, AbortToken);
    }

    [Fact]
    public async Task should_fail_without_publishing_when_queue_cannot_be_ensured()
    {
        _pool
            .EnsureQueueForPublishAsync(string.Empty, AbortToken)
            .ReturnsForAnyArgs(
                Task.FromException(new InvalidOperationException("NOT_FOUND - no queue 'queue.orders'"))
            );
        await using var transport = _CreateTransport(MessageLane.Queue);

        var result = await transport.SendAsync(_CreateMessage("orders"), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<MessageSendFailedException>();
        await _pool.DidNotReceiveWithAnyArgs().Rent(AbortToken);
    }

    [Fact]
    public async Task should_fail_and_forget_ensured_queue_when_broker_returns_message()
    {
        _FailPublishWith(
            new PublishReturnException(1, "unroutable", "test.exchange.queue", "queue.orders", 312, "NO_ROUTE")
        );
        await using var transport = _CreateTransport(MessageLane.Queue);

        var result = await transport.SendAsync(_CreateMessage("orders"), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.Exception!.InnerException.Should().BeOfType<PublishReturnException>();
        _pool.Received(1).ForgetQueueForPublish("orders");
        _pool.Received(1).Return(_channel);
    }

    [Fact]
    public async Task should_end_a_publish_the_broker_rejected_with_precondition_failed_for_good()
    {
        _FailPublishWith(
            new AlreadyClosedException(
                new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.PreconditionFailed, "PRECONDITION_FAILED")
            )
        );
        await using var transport = _CreateTransport();

        var result = await transport.SendAsync(_CreateMessage(), AbortToken);

        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        result.Exception!.Message.Should().Contain("ClaimCheck(");
    }

    [Fact]
    public async Task should_keep_retrying_when_declaring_the_queue_fails_with_precondition_failed()
    {
        // A queue declared elsewhere with other arguments is topology a deploy fixes, not a refusal of this message.
        _pool
            .EnsureQueueForPublishAsync(string.Empty, AbortToken)
            .ReturnsForAnyArgs(
                Task.FromException(
                    new OperationInterruptedException(
                        new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.PreconditionFailed, "inequivalent arg")
                    )
                )
            );
        await using var transport = _CreateTransport(MessageLane.Queue);

        var result = await transport.SendAsync(_CreateMessage("orders"), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeFalse();
    }

    [Fact]
    public async Task should_end_a_publish_the_broker_refused_access_to_for_good()
    {
        _FailPublishWith(
            new AlreadyClosedException(
                new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.AccessRefused, "ACCESS_REFUSED")
            )
        );
        await using var transport = _CreateTransport();

        var result = await transport.SendAsync(_CreateMessage(), AbortToken);

        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        result.Exception!.InnerException.Should().BeOfType<AlreadyClosedException>();
    }

    [Theory]
    [InlineData(Constants.PreconditionFailed)]
    [InlineData(Constants.AccessRefused)]
    public async Task should_keep_retrying_a_channel_close_during_publish_when_publish_confirms_are_off(int replyCode)
    {
        // Without confirms the publish returns before the broker answers, so this close may be an earlier message's.
        _pool.PublishConfirms.Returns(false);
        _FailPublishWith(
            new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Peer, (ushort)replyCode, "closed"))
        );
        await using var transport = _CreateTransport();

        var result = await transport.SendAsync(_CreateMessage(), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeFalse();
        result.IsBrokerUnreachable.Should().BeFalse();
    }

    [Fact]
    public async Task should_end_a_publish_whose_queue_declare_the_broker_refused_access_to_for_good()
    {
        // A declare is a round trip, so its refusal belongs to this send even without publisher confirms.
        _pool.PublishConfirms.Returns(false);
        _pool
            .EnsureQueueForPublishAsync(string.Empty, AbortToken)
            .ReturnsForAnyArgs(
                Task.FromException(
                    new OperationInterruptedException(
                        new ShutdownEventArgs(ShutdownInitiator.Peer, Constants.AccessRefused, "ACCESS_REFUSED")
                    )
                )
            );
        await using var transport = _CreateTransport(MessageLane.Queue);

        var result = await transport.SendAsync(_CreateMessage("orders"), AbortToken);

        result.IsPermanent.Should().BeTrue();
        result.IsBrokerUnreachable.Should().BeFalse();
        await _channel
            .DidNotReceiveWithAnyArgs()
            .BasicPublishAsync(
                string.Empty,
                string.Empty,
                false,
                new BasicProperties(),
                ReadOnlyMemory<byte>.Empty,
                AbortToken
            );
    }

    private RabbitMqTransport _CreateTransport(
        MessageLane lane = MessageLane.Bus,
        TimeProvider? timeProvider = null,
        bool deadLettering = false
    ) => new(_logger, _pool, lane, timeProvider, deadLettering);

    private void _FailPublishWith(Exception exception)
    {
        _channel
            .BasicPublishAsync(
                string.Empty,
                string.Empty,
                false,
                new BasicProperties(),
                ReadOnlyMemory<byte>.Empty,
                AbortToken
            )
            .ReturnsForAnyArgs(_ => ValueTask.FromException(exception));
    }

    private (
        string Exchange,
        string RoutingKey,
        bool Mandatory,
        BasicProperties Properties,
        ReadOnlyMemory<byte> Body
    ) _SinglePublishedCall()
    {
        var args = _channel
            .ReceivedCalls()
            .Should()
            .ContainSingle(c =>
                string.Equals(c.GetMethodInfo().Name, nameof(IChannel.BasicPublishAsync), StringComparison.Ordinal)
            )
            .Subject.GetArguments();

        return (
            (string)args[0]!,
            (string)args[1]!,
            (bool)args[2]!,
            (BasicProperties)args[3]!,
            (ReadOnlyMemory<byte>)args[4]!
        );
    }

    private static TransportMessage _CreateMessage(
        string name = "TestMessage",
        string messageId = "msg-123",
        byte[]? body = null,
        (string Key, string? Value)[]? extraHeaders = null
    )
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = messageId,
            [MessagingHeaders.MessageName] = name,
        };

        if (extraHeaders is not null)
        {
            foreach (var (key, value) in extraHeaders)
            {
                headers[key] = value;
            }
        }

        return new TransportMessage(headers, body ?? "test-body"u8.ToArray());
    }
}
