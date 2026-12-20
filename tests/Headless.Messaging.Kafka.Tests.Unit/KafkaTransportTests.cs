// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MessagingHeaders = Headless.Messaging.Headers;

namespace Tests;

public sealed class KafkaTransportTests : TestBase
{
    private readonly ILogger<KafkaTransport> _logger = NullLogger<KafkaTransport>.Instance;
    private readonly IKafkaProducerProvider _producers;
    private readonly IProducer<string, byte[]> _producer;

    public KafkaTransportTests()
    {
        _producers = Substitute.For<IKafkaProducerProvider>();
        _producer = Substitute.For<IProducer<string, byte[]>>();

        _producers.ServersAddress.Returns("localhost:9092");
        _producers.GetProducer().Returns(_producer);
    }

    [Fact]
    public async Task should_return_failed_result_without_sending_when_sending_after_dispose()
    {
        var transport = new KafkaTransport(_logger, _producers);
        await transport.DisposeAsync();

        var result = await transport.SendAsync(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [MessagingHeaders.MessageId] = "message-1",
                    [MessagingHeaders.MessageName] = "orders",
                },
                "payload"u8.ToArray()
            ),
            AbortToken
        );

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<ObjectDisposedException>();
        _producers.DidNotReceive().GetProducer();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("order-42")]
    public async Task should_map_typed_affinity_to_native_key(string? raw)
    {
        await using var transport = new KafkaTransport(_logger, _producers);
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [MessagingHeaders.MessageId] = "message-1",
            [MessagingHeaders.MessageName] = "orders",
            [MessagingHeaders.RoutingAffinityKey] = "order-42",
        };
        if (raw is not null)
        {
            headers[KafkaMessagingHeaders.KafkaKey] = raw;
        }

        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(new DeliveryResult<string, byte[]> { Status = PersistenceStatus.Persisted });

        var result = await transport.SendAsync(new TransportMessage(headers, "payload"u8.ToArray()), AbortToken);

        result.Succeeded.Should().BeTrue();
        await _producer
            .Received(1)
            .ProduceAsync("orders", Arg.Is<Message<string, byte[]>>(message => message.Key == "order-42"), AbortToken);
    }

    [Fact]
    public async Task should_reject_conflicting_affinity_before_getting_producer()
    {
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [MessagingHeaders.MessageId] = "message-1",
                [MessagingHeaders.MessageName] = "orders",
                [MessagingHeaders.RoutingAffinityKey] = "order-42",
                [KafkaMessagingHeaders.KafkaKey] = "other",
            },
            default
        );

        var act = () => transport.SendAsync(message, AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*conflicts*");
        _producers.DidNotReceive().GetProducer();
    }

    [Fact]
    public async Task should_have_correct_broker_address()
    {
        // given, when
        await using var transport = new KafkaTransport(_logger, _producers);

        // then
        transport.BrokerAddress.Name.Should().Be("kafka");
        transport.BrokerAddress.Endpoint.Should().Be("localhost:9092");
    }

    [Fact]
    public async Task should_propagate_cancellation()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            body: "test-body"u8.ToArray()
        );

        // when
        var act = async () => await transport.SendAsync(message, cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
        _producers.DidNotReceive().GetProducer();
    }

    [Fact]
    public async Task should_produce_message_successfully()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            body: "test-body"u8.ToArray()
        );

        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.Persisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(deliveryResult);

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_return_failed_result_on_exception()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            body: "test-body"u8.ToArray()
        );

        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns<DeliveryResult<string, byte[]>>(_ =>
                throw new ProduceException<string, byte[]>(
                    new Error(ErrorCode.Local_MsgTimedOut, "Timed out"),
                    new DeliveryResult<string, byte[]>()
                )
            );

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<PublisherSentFailedException>();
    }

    [Theory]
    [InlineData(ErrorCode.MsgSizeTooLarge, true)]
    [InlineData(ErrorCode.TopicAuthorizationFailed, true)]
    [InlineData(ErrorCode.UnknownTopicOrPart, false)]
    [InlineData(ErrorCode.RecordListTooLarge, true)]
    [InlineData(ErrorCode.SaslAuthenticationFailed, true)]
    public async Task should_end_only_a_send_the_broker_refused_for_good(ErrorCode code, bool permanent)
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns<DeliveryResult<string, byte[]>>(_ =>
                throw new ProduceException<string, byte[]>(new Error(code), new DeliveryResult<string, byte[]>())
            );

        // when
        var result = await transport.SendAsync(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [MessagingHeaders.MessageId] = "msg-123",
                    [MessagingHeaders.MessageName] = "TestTopic",
                },
                "test-body"u8.ToArray()
            ),
            AbortToken
        );

        // then
        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().Be(permanent);
        result.IsBrokerUnreachable.Should().BeFalse();
    }

    [Fact]
    public async Task should_use_message_id_as_key_by_default()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            body: "test-body"u8.ToArray()
        );

        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.Persisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(deliveryResult);

        // when
        await transport.SendAsync(message, AbortToken);

        // then
        await _producer
            .Received(1)
            .ProduceAsync(
                "TestTopic",
                Arg.Is<Message<string, byte[]>>(m => m.Key == "msg-123"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_use_custom_key_when_kafka_key_header_provided()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
                { KafkaMessagingHeaders.KafkaKey, "custom-partition-key" },
            },
            body: "test-body"u8.ToArray()
        );

        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.Persisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(deliveryResult);

        // when
        await transport.SendAsync(message, AbortToken);

        // then
        await _producer
            .Received(1)
            .ProduceAsync(
                "TestTopic",
                Arg.Is<Message<string, byte[]>>(m => m.Key == "custom-partition-key"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_use_message_id_when_kafka_key_is_empty()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
                { KafkaMessagingHeaders.KafkaKey, "" },
            },
            body: "test-body"u8.ToArray()
        );

        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.Persisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(deliveryResult);

        // when
        await transport.SendAsync(message, AbortToken);

        // then
        await _producer
            .Received(1)
            .ProduceAsync(
                "TestTopic",
                Arg.Is<Message<string, byte[]>>(m => m.Key == "msg-123"),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_include_headers_in_published_message()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
                { "CustomHeader", "CustomValue" },
            },
            body: "test-body"u8.ToArray()
        );

        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.Persisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(deliveryResult);

        // when
        await transport.SendAsync(message, AbortToken);

        // then
        await _producer
            .Received(1)
            .ProduceAsync(
                Arg.Any<string>(),
                Arg.Is<Message<string, byte[]>>(m => m.Headers != null && m.Headers.Count == 3),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_reuse_whole_array_body_when_publishing()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var body = "test-body"u8.ToArray();
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            body: body
        );

        Message<string, byte[]>? producedMessage = null;
        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.Persisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(
                Arg.Any<string>(),
                Arg.Do<Message<string, byte[]>>(m => producedMessage = m),
                Arg.Any<CancellationToken>()
            )
            .Returns(deliveryResult);

        // when
        await transport.SendAsync(message, AbortToken);

        // then
        producedMessage.Should().NotBeNull();
        producedMessage!.Value.Should().BeSameAs(body);
    }

    [Fact]
    public async Task should_copy_sliced_body_when_publishing()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var source = "xxbodyyy"u8.ToArray();
        var body = new ReadOnlyMemory<byte>(source, 2, 4);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            body: body
        );

        Message<string, byte[]>? producedMessage = null;
        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.Persisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(
                Arg.Any<string>(),
                Arg.Do<Message<string, byte[]>>(m => producedMessage = m),
                Arg.Any<CancellationToken>()
            )
            .Returns(deliveryResult);

        // when
        await transport.SendAsync(message, AbortToken);

        // then
        producedMessage.Should().NotBeNull();
        producedMessage!.Value.Should().Equal("body"u8.ToArray());
        producedMessage.Value.Should().NotBeSameAs(source);
    }

    [Fact]
    public async Task should_handle_null_header_values()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
                { "NullHeader", null },
            },
            body: "test-body"u8.ToArray()
        );

        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.Persisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(deliveryResult);

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_fail_when_status_is_possibly_persisted()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            body: "test-body"u8.ToArray()
        );

        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.PossiblyPersisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(deliveryResult);

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<PublisherSentFailedException>();
        result.Exception!.Message.Should().Contain("persisted failed");
    }

    [Fact]
    public async Task should_fail_when_status_is_not_persisted()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-123" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            body: "test-body"u8.ToArray()
        );

        var deliveryResult = new DeliveryResult<string, byte[]>
        {
            Status = PersistenceStatus.NotPersisted,
            Topic = "TestTopic",
        };
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(deliveryResult);

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<PublisherSentFailedException>();
        result.Exception!.Message.Should().Contain("persisted failed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_discard_the_shared_producer_only_after_a_fatal_error(bool isFatal)
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns<DeliveryResult<string, byte[]>>(_ =>
                throw new ProduceException<string, byte[]>(
                    new Error(ErrorCode.Local_Fatal, "fatal", isFatal),
                    new DeliveryResult<string, byte[]>()
                )
            );
        var message = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { MessagingHeaders.MessageId, "msg-1" },
                { MessagingHeaders.MessageName, "TestTopic" },
            },
            "body"u8.ToArray()
        );

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeFalse();
        _producers.Received(isFatal ? 1 : 0).DiscardFailedProducer(_producer);
    }

    [Fact]
    public async Task should_send_every_message_through_the_one_shared_producer()
    {
        // given
        await using var transport = new KafkaTransport(_logger, _producers);
        _producer
            .ProduceAsync(Arg.Any<string>(), Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>())
            .Returns(new DeliveryResult<string, byte[]> { Status = PersistenceStatus.Persisted, Topic = "TestTopic" });

        // when
        var results = await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(i =>
                    transport.SendAsync(
                        new TransportMessage(
                            new Dictionary<string, string?>(StringComparer.Ordinal)
                            {
                                { MessagingHeaders.MessageId, $"msg-{i}" },
                                { MessagingHeaders.MessageName, "TestTopic" },
                            },
                            "body"u8.ToArray()
                        ),
                        AbortToken
                    )
                )
        );

        // then
        results.Should().OnlyContain(result => result.Succeeded);
        await _producer
            .Received(8)
            .ProduceAsync("TestTopic", Arg.Any<Message<string, byte[]>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_complete_without_error_when_dispose_async()
    {
        // given
        var transport = new KafkaTransport(_logger, _producers);

        // when
        await transport.DisposeAsync();

        // then - no exception thrown
    }
}
