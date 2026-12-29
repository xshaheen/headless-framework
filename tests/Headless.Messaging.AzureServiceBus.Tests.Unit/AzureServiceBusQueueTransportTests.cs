// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus;
using Headless.Messaging;
using Headless.Messaging.AzureServiceBus;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;

namespace Tests;

public sealed class AzureServiceBusQueueTransportTests : TestBase
{
    private static readonly IOptions<AzureServiceBusMessagingOptions> _Options = Options.Create(
        new AzureServiceBusMessagingOptions
        {
            ConnectionString =
                "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey",
        }
    );

    private static AzureServiceBusQueueTransport _CreateTransport(IAzureServiceBusClientPool pool)
    {
        return new AzureServiceBusQueueTransport(NullLogger<AzureServiceBusQueueTransport>.Instance, _Options, pool);
    }

    [Fact]
    public async Task should_return_failed_result_without_sending_when_sending_after_dispose()
    {
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var transport = _CreateTransport(pool);
        await transport.DisposeAsync();

        var result = await transport.SendAsync(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "message-1",
                    [Headers.MessageName] = "orders",
                },
                "payload"u8.ToArray()
            ),
            AbortToken
        );

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<ObjectDisposedException>();
        pool.DidNotReceive().GetSender(Arg.Any<string>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("order-42")]
    public async Task should_map_affinity_to_native_session(string? raw)
    {
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var sender = Substitute.For<ServiceBusSender>();
        pool.GetSender("orders").Returns(sender);
        var options = Options.Create(new AzureServiceBusMessagingOptions { EnableSessions = true });
        await using var transport = new AzureServiceBusQueueTransport(
            NullLogger<AzureServiceBusQueueTransport>.Instance,
            options,
            pool
        );
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "message-1",
            [Headers.MessageName] = "orders",
            [Headers.RoutingAffinityKey] = "order-42",
        };
        if (raw is not null)
        {
            headers[AzureServiceBusMessagingHeaders.SessionId] = raw;
            headers[AzureServiceBusMessagingHeaders.PartitionKey] = raw;
        }

        var result = await transport.SendAsync(new TransportMessage(headers, default), AbortToken);

        result.Succeeded.Should().BeTrue();
        await sender
            .Received(1)
            .SendMessageAsync(Arg.Is<ServiceBusMessage>(message => message.SessionId == "order-42"), AbortToken);
    }

    [Fact]
    public async Task should_carry_affinity_as_a_header_without_a_session_when_sessions_are_off()
    {
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var sender = Substitute.For<ServiceBusSender>();
        pool.GetSender("orders").Returns(sender);
        var options = Options.Create(new AzureServiceBusMessagingOptions { EnableSessions = false });
        await using var transport = new AzureServiceBusQueueTransport(
            NullLogger<AzureServiceBusQueueTransport>.Instance,
            options,
            pool
        );
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "message-1",
            [Headers.MessageName] = "orders",
            [Headers.RoutingAffinityKey] = "order-42",
        };

        var result = await transport.SendAsync(new TransportMessage(headers, default), AbortToken);

        result.Succeeded.Should().BeTrue();
        await sender
            .Received(1)
            .SendMessageAsync(
                Arg.Is<ServiceBusMessage>(message =>
                    message.SessionId == null
                    && (string)message.ApplicationProperties[Headers.RoutingAffinityKey] == "order-42"
                ),
                AbortToken
            );
    }

    [Theory]
    [InlineData(true, "other")]
    public async Task should_reject_invalid_affinity_before_creating_sender(bool sessions, string? raw)
    {
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var options = Options.Create(new AzureServiceBusMessagingOptions { EnableSessions = sessions });
        await using var transport = new AzureServiceBusQueueTransport(
            NullLogger<AzureServiceBusQueueTransport>.Instance,
            options,
            pool
        );
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "message-1",
            [Headers.MessageName] = "orders",
            [Headers.RoutingAffinityKey] = "order-42",
        };
        if (raw is not null)
        {
            headers[AzureServiceBusMessagingHeaders.PartitionKey] = raw;
        }

        var result = await transport.SendAsync(new TransportMessage(headers, default), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeTrue();
        pool.DidNotReceive().GetSender(Arg.Any<string>());
    }

    [Fact]
    public async Task should_permanently_reject_conflicting_session_and_partition_key_without_affinity()
    {
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var options = Options.Create(new AzureServiceBusMessagingOptions { EnableSessions = true });
        await using var transport = new AzureServiceBusQueueTransport(
            NullLogger<AzureServiceBusQueueTransport>.Instance,
            options,
            pool
        );
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "message-1",
            [Headers.MessageName] = "orders",
            [AzureServiceBusMessagingHeaders.SessionId] = "session-1",
            [AzureServiceBusMessagingHeaders.PartitionKey] = "partition-2",
        };

        var result = await transport.SendAsync(new TransportMessage(headers, default), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeTrue();
        pool.DidNotReceive().GetSender(Arg.Any<string>());
    }

    [Fact]
    public async Task should_hash_long_message_id_and_fallback_session_id_to_service_bus_limit()
    {
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var sender = Substitute.For<ServiceBusSender>();
        var sent = new List<ServiceBusMessage>();
        sender
            .SendMessageAsync(Arg.Any<ServiceBusMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent.Add(call.Arg<ServiceBusMessage>());
                return Task.CompletedTask;
            });
        pool.GetSender("orders").Returns(sender);
        var options = Options.Create(new AzureServiceBusMessagingOptions { EnableSessions = true });
        await using var transport = new AzureServiceBusQueueTransport(
            NullLogger<AzureServiceBusQueueTransport>.Instance,
            options,
            pool
        );
        var longMessageId = new string('m', 150);
        var message = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = longMessageId,
                [Headers.MessageName] = "orders",
            },
            "payload"u8.ToArray()
        );

        var first = await transport.SendAsync(message, AbortToken);
        var second = await transport.SendAsync(message, AbortToken);

        first.Succeeded.Should().BeTrue("the send failed with {0}", first.Exception);
        second.Succeeded.Should().BeTrue("the send failed with {0}", second.Exception);
        sent.Should().HaveCount(2);
        sent[0].MessageId.Should().StartWith("sha256:");
        sent[0].MessageId.Length.Should().BeLessThanOrEqualTo(128);
        sent[0].SessionId.Should().Be(sent[0].MessageId);
        sent[1].MessageId.Should().Be(sent[0].MessageId);
        sent[0].ApplicationProperties[Headers.MessageId].Should().Be(longMessageId);
    }

    [Fact]
    public async Task should_return_correct_broker_address()
    {
        // given
        await using var transport = _CreateTransport(Substitute.For<IAzureServiceBusClientPool>());

        // when
        var brokerAddress = transport.BrokerAddress;

        // then
        brokerAddress.Name.Should().Be("servicebus");
        brokerAddress.Endpoint.Should().Be("sb://mynamespace.servicebus.windows.net/");
    }

    [Fact]
    public async Task should_send_message_to_pooled_queue_sender()
    {
        // given
        var sender = Substitute.For<ServiceBusSender>();
        sender.SendMessageAsync(Arg.Any<ServiceBusMessage>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var pool = Substitute.For<IAzureServiceBusClientPool>();
        pool.GetSender("OrderCreated").Returns(sender);

        await using var transport = _CreateTransport(pool);

        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageName] = "OrderCreated",
                [Headers.MessageId] = "message-1",
            },
            body: """{"id":42}"""u8.ToArray()
        );

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        pool.Received(1).GetSender("OrderCreated");
        await sender
            .Received(1)
            .SendMessageAsync(
                Arg.Is<ServiceBusMessage>(m =>
                    m.Subject == "OrderCreated" && m.ApplicationProperties[Headers.MessageId].ToString() == "message-1"
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_return_failed_when_send_fails()
    {
        // given
        var sender = Substitute.For<ServiceBusSender>();
        sender
            .SendMessageAsync(Arg.Any<ServiceBusMessage>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ServiceBusException("Network error", ServiceBusFailureReason.ServiceBusy));

        var pool = Substitute.For<IAzureServiceBusClientPool>();
        pool.GetSender("OrderCreated").Returns(sender);

        await using var transport = _CreateTransport(pool);

        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageName] = "OrderCreated",
                [Headers.MessageId] = "message-1",
            },
            body: "test"u8.ToArray()
        );

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeFalse();
        result.Exception.Should().NotBeNull();
        result.Exception!.Message.Should().Contain("Network error");
    }

    [Fact]
    public async Task should_propagate_cancellation()
    {
        // given
        var sender = Substitute.For<ServiceBusSender>();
        sender
            .SendMessageAsync(Arg.Any<ServiceBusMessage>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException());

        var pool = Substitute.For<IAzureServiceBusClientPool>();
        pool.GetSender("OrderCreated").Returns(sender);

        await using var transport = _CreateTransport(pool);

        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageName] = "OrderCreated",
                [Headers.MessageId] = "message-1",
            },
            body: "test"u8.ToArray()
        );

        // when
        var act = () => transport.SendAsync(message, AbortToken);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
