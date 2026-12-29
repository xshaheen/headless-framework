// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.MultiTenancy;
using Microsoft.Extensions.Options;

namespace Tests.Internal;

public sealed class MessagePublishRequestFactoryMetadataTests
{
    [Fact]
    public void should_take_the_name_from_the_topic_and_the_contract_from_its_message_type()
    {
        // given
        var factory = _CreateFactory();

        // when
        var prepared = factory.Create(OrderPlaced.Topic, new OrderPlaced("order-1"));

        // then
        prepared.MessageName.Should().Be("orders.placed");
        prepared.Message.Headers[Headers.MessageName].Should().Be("orders.placed");
        prepared.Message.Headers[Headers.ContractVersion].Should().Be("2");
        prepared.Message.Headers[Headers.Type].Should().Be(nameof(OrderPlaced));
    }

    [Fact]
    public void should_send_under_a_run_time_name_that_differs_from_the_declared_topic()
    {
        // given
        var factory = _CreateFactory();

        // when
        var prepared = factory.Create(
            SignalTopic.FromRuntimeName<OrderPlaced>("orders.placed.eu"),
            new OrderPlaced("order-1")
        );

        // then
        prepared.MessageName.Should().Be("orders.placed.eu");
        prepared.Message.Headers[Headers.MessageName].Should().Be("orders.placed.eu");
        prepared.Message.Headers[Headers.Type].Should().Be(nameof(OrderPlaced));
    }

    private static MessagePublishRequestFactory _CreateFactory()
    {
        var registry = new ConsumerRegistry();
        var registrations = new[]
        {
            new MessageRegistration(
                typeof(OrderPlaced),
                MessageLane.Bus,
                OrderPlaced.Topic.Name,
                CorrelationSelector: null,
                ProviderConfigs: new Dictionary<Type, object>(),
                Consumers: [],
                ContractVersion: "2"
            ),
        };

        return new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            Options.Create(new MessagingOptions()),
            registry,
            new NullCurrentTenant(),
            new MessageMetadataRegistry(registrations, registry)
        );
    }

    private sealed record OrderPlaced(string OrderId)
    {
        public static readonly SignalTopic<OrderPlaced> Topic = new("orders.placed");
    }
}
