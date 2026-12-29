// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Messaging.ServiceBus;
using Headless.Messaging;
using Headless.Messaging.AzureServiceBus;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;

namespace Tests;

public sealed class ServiceBusTransportTests : TestBase
{
    private readonly IOptions<AzureServiceBusMessagingOptions> _options;

    public ServiceBusTransportTests()
    {
        var config = new AzureServiceBusMessagingOptions
        {
            ConnectionString =
                "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey",
        };

        config.ConfigureCustomProducer<EntityCreated>(cfg => cfg.UseTopic("entity-created").WithSubscription());

        _options = Options.Create(config);
    }

    private static AzureServiceBusTransport _CreateTransport(IOptions<AzureServiceBusMessagingOptions> options)
    {
        return new AzureServiceBusTransport(
            NullLogger<AzureServiceBusTransport>.Instance,
            options,
            Substitute.For<IAzureServiceBusClientPool>()
        );
    }

    private static AzureServiceBusTransport _CreateTransport(
        IOptions<AzureServiceBusMessagingOptions> options,
        IAzureServiceBusClientPool pool
    )
    {
        return new AzureServiceBusTransport(NullLogger<AzureServiceBusTransport>.Instance, options, pool);
    }

    [Fact]
    public async Task should_return_failed_result_without_sending_when_sending_after_dispose()
    {
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var transport = _CreateTransport(_options, pool);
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

    [Fact]
    public async Task should_map_affinity_using_custom_producer_sessions_when_global_sessions_are_disabled()
    {
        var options = new AzureServiceBusMessagingOptions { EnableSessions = false };
        options.CustomProducers.Add(
            new Headless.Messaging.AzureServiceBus.ServiceBusProducerDescriptor(
                "custom.orders",
                "custom-topic",
                createSubscription: false,
                enableSessions: true
            )
        );
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var sender = Substitute.For<ServiceBusSender>();
        pool.GetSender("custom-topic").Returns(sender);
        await using var transport = _CreateTransport(Options.Create(options), pool);
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "message-1",
            [Headers.MessageName] = "custom.orders",
            [Headers.RoutingAffinityKey] = "order-42",
        };

        var result = await transport.SendAsync(new TransportMessage(headers, "payload"u8.ToArray()), AbortToken);

        result.Succeeded.Should().BeTrue();
        await sender
            .Received(1)
            .SendMessageAsync(Arg.Is<ServiceBusMessage>(message => message.SessionId == "order-42"), AbortToken);
    }

    [Fact]
    public async Task should_enable_sessions_for_other_messages_sharing_a_session_enabled_topic()
    {
        // given: global sessions are disabled, one custom producer enables sessions on the default topic, and
        // another enables sessions on a shared custom topic alongside a non-session producer on that same topic
        var options = new AzureServiceBusMessagingOptions { EnableSessions = false, TopicPath = "shared-default" };
        options.CustomProducers.Add(
            new Headless.Messaging.AzureServiceBus.ServiceBusProducerDescriptor(
                "orders.session",
                "shared-default",
                createSubscription: true,
                enableSessions: true
            )
        );
        options.CustomProducers.Add(
            new Headless.Messaging.AzureServiceBus.ServiceBusProducerDescriptor(
                "billing.session",
                "shared-custom",
                createSubscription: true,
                enableSessions: true
            )
        );
        options.CustomProducers.Add(
            new Headless.Messaging.AzureServiceBus.ServiceBusProducerDescriptor(
                "billing.plain",
                "shared-custom",
                createSubscription: true,
                enableSessions: false
            )
        );
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        var defaultSender = Substitute.For<ServiceBusSender>();
        var customSender = Substitute.For<ServiceBusSender>();
        pool.GetSender("shared-default").Returns(defaultSender);
        pool.GetSender("shared-custom").Returns(customSender);
        await using var transport = _CreateTransport(Options.Create(options), pool);

        // when: sending an unconfigured message on the default topic and a plain producer on the shared custom topic
        var defaultResult = await transport.SendAsync(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "msg-default",
                    [Headers.MessageName] = "orders.unconfigured",
                    [Headers.RoutingAffinityKey] = "tenant-1",
                },
                "payload"u8.ToArray()
            ),
            AbortToken
        );
        var customResult = await transport.SendAsync(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "msg-custom",
                    [Headers.MessageName] = "billing.plain",
                    [Headers.RoutingAffinityKey] = "tenant-2",
                },
                "payload"u8.ToArray()
            ),
            AbortToken
        );

        // then: both messages carry SessionId because their destination topics require sessions
        defaultResult.Succeeded.Should().BeTrue();
        customResult.Succeeded.Should().BeTrue();
        await defaultSender
            .Received(1)
            .SendMessageAsync(Arg.Is<ServiceBusMessage>(message => message.SessionId == "tenant-1"), AbortToken);
        await customSender
            .Received(1)
            .SendMessageAsync(Arg.Is<ServiceBusMessage>(message => message.SessionId == "tenant-2"), AbortToken);
    }

    [Fact]
    public async Task should_have_correct_broker_address()
    {
        // given, when
        await using var transport = _CreateTransport(_options);

        // then
        transport.BrokerAddress.Name.Should().Be("servicebus");
        transport.BrokerAddress.Endpoint.Should().Be("sb://mynamespace.servicebus.windows.net/");
    }

    [Fact]
    public async Task should_have_correct_broker_address_when_using_namespace()
    {
        // given
        var options = Options.Create(
            new AzureServiceBusMessagingOptions { Namespace = "sb://custom.servicebus.windows.net/" }
        );

        // when
        await using var transport = _CreateTransport(options);

        // then
        transport.BrokerAddress.Endpoint.Should().Be("sb://custom.servicebus.windows.net/");
    }

    [Fact]
    public async Task should_use_custom_topic_for_configured_producer()
    {
        // given
        await using var transport = _CreateTransport(_options);

        var transportMessage = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { Headers.MessageName, nameof(EntityCreated) },
            },
            body: null
        );

        // when
        var producer = transport.CreateProducerForMessage(transportMessage);

        // then
        producer.MessageTypeName.Should().Be(nameof(EntityCreated));
        producer.TopicPath.Should().Be("entity-created");
    }

    [Fact]
    public async Task should_use_default_topic_for_unconfigured_producer()
    {
        // given
        await using var transport = _CreateTransport(_options);

        var transportMessage = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { Headers.MessageName, nameof(EntityDeleted) },
            },
            body: null
        );

        // when
        var producer = transport.CreateProducerForMessage(transportMessage);

        // then
        producer.MessageTypeName.Should().Be(nameof(EntityDeleted));
        producer.TopicPath.Should().Be(_options.Value.TopicPath);
    }

    [Fact]
    public async Task should_preserve_create_subscription_setting_from_custom_producer()
    {
        // given
        await using var transport = _CreateTransport(_options);

        var transportMessage = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { Headers.MessageName, nameof(EntityCreated) },
            },
            body: null
        );

        // when
        var producer = transport.CreateProducerForMessage(transportMessage);

        // then
        producer.CreateSubscription.Should().BeTrue();
    }

    [Fact]
    public async Task should_use_default_subscription_setting_for_unconfigured_producer()
    {
        // given
        await using var transport = _CreateTransport(_options);

        var transportMessage = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { Headers.MessageName, "UnknownMessage" },
            },
            body: null
        );

        // when
        var producer = transport.CreateProducerForMessage(transportMessage);

        // then
        producer.CreateSubscription.Should().BeTrue(); // Default is true
    }

    [Fact]
    public async Task should_use_custom_topic_path_from_options()
    {
        // given
        var options = Options.Create(
            new AzureServiceBusMessagingOptions
            {
                ConnectionString =
                    "Endpoint=sb://mynamespace.servicebus.windows.net/;SharedAccessKeyName=myPolicy;SharedAccessKey=myKey",
                TopicPath = "custom-topic",
            }
        );

        await using var transport = _CreateTransport(options);

        var transportMessage = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal) { { Headers.MessageName, "SomeMessage" } },
            body: null
        );

        // when
        var producer = transport.CreateProducerForMessage(transportMessage);

        // then
        producer.TopicPath.Should().Be("custom-topic");
    }

    [Fact]
    public async Task should_dispose_without_error_when_no_messages_sent()
    {
        // given
        await using var transport = _CreateTransport(_options);

        // when
        var act = async () => await transport.DisposeAsync();

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_send_message_to_pooled_topic_sender()
    {
        // given
        var sender = Substitute.For<ServiceBusSender>();
        sender.SendMessageAsync(Arg.Any<ServiceBusMessage>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var pool = Substitute.For<IAzureServiceBusClientPool>();
        pool.GetSender("entity-created").Returns(sender);

        await using var transport = _CreateTransport(_options, pool);

        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { Headers.MessageName, nameof(EntityCreated) },
                { Headers.MessageId, "message-1" },
            },
            body: """{"id":42}"""u8.ToArray()
        );

        // when
        var result = await transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        pool.Received(1).GetSender("entity-created");
        await sender
            .Received(1)
            .SendMessageAsync(
                Arg.Is<ServiceBusMessage>(m =>
                    m.Subject == nameof(EntityCreated)
                    && m.ApplicationProperties[Headers.MessageId].ToString() == "message-1"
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
        pool.GetSender("entity-created").Returns(sender);

        await using var transport = _CreateTransport(_options, pool);

        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { Headers.MessageName, nameof(EntityCreated) },
                { Headers.MessageId, "message-1" },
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
        pool.GetSender("entity-created").Returns(sender);

        await using var transport = _CreateTransport(_options, pool);

        var message = new TransportMessage(
            headers: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                { Headers.MessageName, nameof(EntityCreated) },
                { Headers.MessageId, "message-1" },
            },
            body: "test"u8.ToArray()
        );

        // when
        var act = () => transport.SendAsync(message);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_permanently_reject_overlong_partition_key_before_creating_sender()
    {
        var pool = Substitute.For<IAzureServiceBusClientPool>();
        await using var transport = _CreateTransport(_options, pool);
        var message = new TransportMessage(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = "message-1",
                [Headers.MessageName] = nameof(EntityCreated),
                [AzureServiceBusMessagingHeaders.PartitionKey] = new string('p', 129),
            },
            "payload"u8.ToArray()
        );

        var result = await transport.SendAsync(message, AbortToken);

        result.Succeeded.Should().BeFalse();
        result.IsPermanent.Should().BeTrue();
        pool.DidNotReceive().GetSender(Arg.Any<string>());
    }

    [Fact]
    public void should_parse_scheduled_enqueue_time_utc_as_utc_when_offset_is_omitted()
    {
        var withoutOffset = AzureServiceBusMessageBuilder.Build(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "message-1",
                    [Headers.MessageName] = nameof(EntityCreated),
                    [AzureServiceBusMessagingHeaders.ScheduledEnqueueTimeUtc] = "2026-12-25 19:00:00",
                },
                "payload"u8.ToArray()
            ),
            MessageLane.Bus,
            enableSessions: false
        );

        var withOffset = AzureServiceBusMessageBuilder.Build(
            new TransportMessage(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = "message-2",
                    [Headers.MessageName] = nameof(EntityCreated),
                    [AzureServiceBusMessagingHeaders.ScheduledEnqueueTimeUtc] = "2026-12-25T21:00:00+02:00",
                },
                "payload"u8.ToArray()
            ),
            MessageLane.Bus,
            enableSessions: false
        );

        var expected = new DateTimeOffset(2026, 12, 25, 19, 0, 0, TimeSpan.Zero);
        withoutOffset.ScheduledEnqueueTime.Should().Be(expected);
        withoutOffset.ScheduledEnqueueTime.Offset.Should().Be(TimeSpan.Zero);
        withOffset.ScheduledEnqueueTime.Should().Be(expected);
        withOffset.ScheduledEnqueueTime.Offset.Should().Be(TimeSpan.Zero);
    }
}

internal sealed record EntityCreated(Guid Id);

internal sealed record EntityDeleted(Guid Id);
