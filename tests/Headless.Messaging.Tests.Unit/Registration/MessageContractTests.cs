// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Reflection;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Helpers;

namespace Tests.Registration;

public sealed class MessageContractTests : TestBase
{
    private const string _OrderPlacedName = "orders.placed";

    [Fact]
    public void should_resolve_the_contract_name_on_both_lanes()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1"));
        _AddMessagingHost(services);
        services.ConfigureMessaging(messaging =>
        {
            messaging.AddConsumer<OrderPlacedBusHandler>();
            messaging.AddConsumer<OrderPlacedQueueHandler>();
        });
        using var provider = services.BuildServiceProvider();

        // when
        var consumers = provider.GetRequiredService<ConsumerRegistry>().GetAll();
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();

        // then
        consumers
            .Select(consumer => (consumer.Lane, consumer.MessageName))
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, _OrderPlacedName), (MessageLane.Queue, _OrderPlacedName)]);
        routes
            .Select(route => (route.Route.Lane, route.Route.MessageName, route.ContractVersion))
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, _OrderPlacedName, "1"), (MessageLane.Queue, _OrderPlacedName, "1")]);
    }

    [Fact]
    public void should_merge_identical_declarations_from_several_modules()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.ConfigureMessaging(_DeclareOrderContracts);
        _AddMessagingHost(services);
        services.ConfigureMessaging(_DeclareOrderContracts);
        using var provider = services.BuildServiceProvider();

        // then
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();
        routes
            .Select(route => (route.Route.Lane, route.Route.MessageName, route.ContractVersion))
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, _OrderPlacedName, "2"), (MessageLane.Queue, _OrderPlacedName, "2")]);
        routes.Should().OnlyContain(route => route.CorrelationSelector!(new OrderPlaced("order-7")) == "order-7");
        provider.GetRequiredService<ConsumerRegistry>().Contracts.Should().ContainSingle();
    }

    [Fact]
    public void should_fail_naming_both_declarations_when_names_differ()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1"));
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<OrderPlaced>("orders.order-placed"), MessageLanes.Both, "1")
        );
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*{nameof(OrderPlaced)}*conflicting*\"{_OrderPlacedName}\"), MessageLanes.Both, \"1\"*\"orders.order-placed\"), MessageLanes.Both, \"1\"*"
            );
    }

    [Fact]
    public void should_fail_naming_both_declarations_when_versions_differ()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1"));
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "2"));
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                $"*conflicting*\"{_OrderPlacedName}\"), MessageLanes.Both, \"1\"*\"{_OrderPlacedName}\"), MessageLanes.Both, \"2\"*"
            );
    }

    [Fact]
    public void should_fail_when_declarations_differ_only_in_lane_settings()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1"));
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnBus(bus => bus.WithDeliveryMode(DeliveryMode.Direct))
        );
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*conflicting*Bus: defaults*Bus: delivery mode Direct*");
    }

    [Fact]
    public void should_apply_a_provider_setting_to_the_lane_that_declares_it_only()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnBus(bus => _SetProviderConfig(bus, new PartitionSetting("customer")))
        );
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();

        // then
        routes
            .Single(route => route.Route.Lane == MessageLane.Bus)
            .ProviderConfigs.Should()
            .ContainSingle()
            .Which.Value.Should()
            .Be(new PartitionSetting("customer"));
        routes.Single(route => route.Route.Lane == MessageLane.Queue).ProviderConfigs.Should().BeEmpty();
    }

    [Fact]
    public void should_merge_declarations_that_carry_equal_provider_settings()
    {
        // given
        var services = new ServiceCollection();
        static void declare(MessagingContributionBuilder messaging) =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnQueue(queue => _SetProviderConfig(queue, new PartitionSetting("customer")));

        services.ConfigureMessaging(declare);
        services.ConfigureMessaging(declare);
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var contracts = provider.GetRequiredService<ConsumerRegistry>().Contracts;

        // then
        contracts.Should().ContainSingle();
    }

    [Fact]
    public void should_fail_when_declarations_differ_only_in_provider_settings()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnQueue(queue => _SetProviderConfig(queue, new PartitionSetting("customer")))
        );
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnQueue(queue => _SetProviderConfig(queue, new PartitionSetting("region")))
        );
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*conflicting*Queue: provider settings {nameof(PartitionSetting)}*");
    }

    [Fact]
    public void should_apply_queue_settings_to_the_queue_route_only()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnQueue(queue => queue.RequireRoutingAffinity().WithDeliveryMode(DeliveryMode.Direct))
        );
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();

        // then
        routes
            .Select(route => (route.Route.Lane, route.RequiresRoutingAffinity))
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, false), (MessageLane.Queue, true)]);
        _DeliveryModes(provider)
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, (DeliveryMode?)null), (MessageLane.Queue, DeliveryMode.Direct)]);
    }

    [Fact]
    public void should_apply_bus_settings_to_the_bus_route_only()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnBus(bus => bus.RequireRoutingAffinity().WithDeliveryMode(DeliveryMode.Direct))
        );
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();

        // then
        routes
            .Select(route => (route.Route.Lane, route.RequiresRoutingAffinity))
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, true), (MessageLane.Queue, false)]);
        _DeliveryModes(provider)
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, DeliveryMode.Direct), (MessageLane.Queue, (DeliveryMode?)null)]);
    }

    [Fact]
    public void should_mark_only_the_lane_that_declares_raw_payload_as_raw()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "2").OnQueue(queue => queue.RawPayload())
        );
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();
        var gate = provider.GetRequiredService<TransportEnvelopeGate>();

        // then
        routes
            .Select(route => (route.Route.Lane, route.RawPayload))
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, false), (MessageLane.Queue, true)]);
        gate.IsRaw(MessageLane.Queue, _OrderPlacedName).Should().BeTrue();
        gate.IsRaw(MessageLane.Bus, _OrderPlacedName).Should().BeFalse();
    }

    [Fact]
    public void should_fail_when_one_declaration_accepts_raw_payloads_and_another_does_not()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1").OnBus(bus => bus.RawPayload())
        );
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1"));
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build.Should().Throw<InvalidOperationException>().WithMessage("*conflicting*raw payload*");
    }

    [Fact]
    public void should_fail_naming_both_values_when_declarations_differ_only_in_deliver_within()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1").DeliverWithin(TimeSpan.FromMinutes(2))
        );
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1").DeliverWithin(TimeSpan.FromMinutes(5))
        );
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*conflicting*deliver within 00:02:00*deliver within 00:05:00*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_a_non_positive_contract_deliver_within(int seconds)
    {
        // given
        var services = new ServiceCollection();

        // when
        var declare = () =>
            services.ConfigureMessaging(messaging =>
                messaging.Message(OrderPlaced.Topic, MessageLanes.Bus).DeliverWithin(TimeSpan.FromSeconds(seconds))
            );

        // then
        declare.Should().Throw<ArgumentOutOfRangeException>().WithMessage("*DeliverWithin*positive*");
    }

    [Fact]
    public void should_reject_configuring_a_contract_after_its_contribution_returns()
    {
        // given
        var services = new ServiceCollection();
        IMessageContractBuilder<OrderPlaced>? kept = null;
        services.ConfigureMessaging(messaging => kept = messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1"));

        // when
        var configureLate = () => kept!.OnQueue(queue => queue.RequireRoutingAffinity());

        // then
        configureLate
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*inside the ConfigureMessaging callback*");
    }

    [Theory]
    [InlineData(" ", "1")]
    [InlineData(_OrderPlacedName, " ")]
    public void should_reject_an_invalid_name_or_version(string name, string version)
    {
        // given
        var services = new ServiceCollection();

        // when
        var declare = () =>
            services.ConfigureMessaging(messaging =>
                messaging.Message(SignalTopic.FromRuntimeName<OrderPlaced>(name), MessageLanes.Bus, version)
            );

        // then
        declare.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_resolve_the_contract_name_for_a_publish_before_startup()
    {
        // given — a publish that runs before startup, such as one from a hosted service's StartAsync, must already see
        // the declared name rather than cache the convention name.
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Bus));
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var prepared = provider
            .GetRequiredService<IMessagePublishRequestFactory>()
            .Create(OrderPlaced.Topic, new OrderPlaced("order-1"));

        // then
        prepared.MessageName.Should().Be(_OrderPlacedName);
    }

    [Theory]
    [InlineData("orders.same")]
    [InlineData("Orders.Same")]
    public async Task should_reject_two_message_types_declaring_one_contract_name_at_startup(string otherName)
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(SignalTopic.FromRuntimeName<OrderPlaced>("orders.same"), MessageLanes.Bus);
            messaging.Message(SignalTopic.FromRuntimeName<OtherOrderPlaced>(otherName), MessageLanes.Bus);
        });
        _AddMessagingHost(services);
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*OrderPlaced*OtherOrderPlaced*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_isolate_lane_restrictions_per_service_provider_without_affecting_unrestricted_hosts(
        bool buildRestrictedFirst
    )
    {
        // given — two hosts in the same process share one contract declaration method, with zero consumers
        static ServiceProvider BuildHost(bool restrictToQueue)
        {
            var services = new ServiceCollection();
            services.ConfigureMessaging(_DeclareOrderContracts);
            if (restrictToQueue)
            {
                _Restrict<OrderPlaced>(services, MessageLane.Queue);
            }

            _AddMessagingHost(services);
            return services.BuildServiceProvider();
        }

        using var first = BuildHost(buildRestrictedFirst);
        using var second = BuildHost(!buildRestrictedFirst);
        var restricted = buildRestrictedFirst ? first : second;
        var unrestricted = buildRestrictedFirst ? second : first;

        // when
        var restrictedRoutes = restricted.GetRequiredService<IMessageMetadataRegistry>().GetAll();
        var unrestrictedRoutes = unrestricted.GetRequiredService<IMessageMetadataRegistry>().GetAll();

        // then
        restrictedRoutes
            .Select(route => (route.Route.Lane, route.Route.MessageName, route.ContractVersion))
            .Should()
            .BeEquivalentTo([(MessageLane.Queue, _OrderPlacedName, "2")]);
        unrestrictedRoutes
            .Select(route => (route.Route.Lane, route.Route.MessageName, route.ContractVersion))
            .Should()
            .BeEquivalentTo([(MessageLane.Bus, _OrderPlacedName, "2"), (MessageLane.Queue, _OrderPlacedName, "2")]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void should_merge_duplicate_identical_restrictions_and_declarations_in_either_order(bool restrictionFirst)
    {
        // given
        var services = new ServiceCollection();
        if (restrictionFirst)
        {
            _Restrict<OrderPlaced>(services, MessageLane.Queue);
            services.ConfigureMessaging(_DeclareOrderContracts);
            _Restrict<OrderPlaced>(services, MessageLane.Queue);
            services.ConfigureMessaging(_DeclareOrderContracts);
        }
        else
        {
            services.ConfigureMessaging(_DeclareOrderContracts);
            _Restrict<OrderPlaced>(services, MessageLane.Queue);
            services.ConfigureMessaging(_DeclareOrderContracts);
            _Restrict<OrderPlaced>(services, MessageLane.Queue);
        }

        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var registry = provider.GetRequiredService<ConsumerRegistry>();
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();

        // then
        registry.Contracts.Should().ContainSingle();
        registry.DeclaredRoutes.Should().ContainSingle().Which.Lane.Should().Be(MessageLane.Queue);
        routes.Should().ContainSingle().Which.Route.Lane.Should().Be(MessageLane.Queue);
    }

    [Fact]
    public void should_reject_conflicting_lane_restrictions_naming_type_lanes_and_remedy()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(_DeclareOrderContracts);
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        _Restrict<OrderPlaced>(services, MessageLane.Bus);
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build.Should().Throw<InvalidOperationException>().WithMessage($"*{nameof(OrderPlaced)}*Queue*Bus*");
    }

    [Fact]
    public void should_reject_an_undefined_message_lane_restriction_enum()
    {
        // given
        var services = new ServiceCollection();

        // when
        var act = () => services.ConfigureMessaging(m => m.RestrictTo<OrderPlaced>((MessageLane)99));

        // then
        act.Should().Throw<InvalidEnumArgumentException>();
    }

    [Theory]
    [InlineData(MessageLane.Queue, true)]
    [InlineData(MessageLane.Queue, false)]
    [InlineData(MessageLane.Bus, true)]
    [InlineData(MessageLane.Bus, false)]
    public void should_accept_restrict_to_alongside_explicit_message_declaration_in_either_order(
        MessageLane lane,
        bool restrictFirst
    )
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            if (restrictFirst)
            {
                messaging.RestrictTo<OrderPlaced>(lane);
                messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "2");
            }
            else
            {
                messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "2");
                messaging.RestrictTo<OrderPlaced>(lane);
            }
        });
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();

        // then
        routes
            .Select(route => (route.Route.Lane, route.Route.MessageName, route.ContractVersion))
            .Should()
            .BeEquivalentTo([(lane, _OrderPlacedName, "2")]);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("topic-only")]
    [InlineData("convention-only")]
    public void should_reject_restrict_to_without_an_explicit_message_contract_declaration(string backing)
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging => messaging.RestrictTo<OrderPlaced>(MessageLane.Queue));
        if (string.Equals(backing, "topic-only", StringComparison.Ordinal))
        {
            services.ConfigureMessaging(messaging => messaging.AddModule<OrderPlacedTopicModule>());
        }

        _AddMessagingHost(services, setup =>
        {
            if (string.Equals(backing, "convention-only", StringComparison.Ordinal))
            {
                setup.UseConventions(c => c.UseKebabCaseMessageNames());
            }
        });
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(OrderPlaced)}*Queue*Message(topic, lanes)*");
    }

    [Fact]
    public async Task should_keep_excluded_lane_settings_inert_while_preserving_shared_schema_equality()
    {
        // given — a shared contract with real Bus settings (claim check, routing affinity, raw payload, delivery mode,
        // provider config) reused on a Queue-only host without claim-check or Bus routing-affinity providers registered
        static void DeclareShared(MessagingContributionBuilder messaging) =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "2")
                .OnBus(bus =>
                {
                    bus.RequireRoutingAffinity().WithDeliveryMode(DeliveryMode.Direct).RawPayload();
                    _SetProviderConfig(bus, new PartitionSetting("customer"));
                    _SetProviderConfig(bus, new FakeClaimCheckContract(1024));
                })
                .OnQueue(queue => queue.WithDeliveryMode(DeliveryMode.Durable));

        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(DeclareShared);
        services.ConfigureMessaging(DeclareShared);
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        _AddMessagingHost(services);
        await using var provider = services.BuildServiceProvider();

        // when — startup validates active routes only; excluded Bus claim-check and routing-affinity never trigger
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        var registry = provider.GetRequiredService<ConsumerRegistry>();
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();
        var gate = provider.GetRequiredService<TransportEnvelopeGate>();

        registry.Contracts.Should().ContainSingle().Which.Bus.RequiresRoutingAffinity.Should().BeTrue();
        registry.Contracts.Single().Bus.ProviderConfigs.Should().HaveCount(2);
        routes.Should().ContainSingle().Which.Route.Lane.Should().Be(MessageLane.Queue);
        gate.IsRaw(MessageLane.Bus, _OrderPlacedName).Should().BeFalse();
        _DeliveryModes(provider).Should().BeEquivalentTo([(MessageLane.Queue, DeliveryMode.Durable)]);
    }

    [Fact]
    public void should_still_reject_mismatched_excluded_lane_settings_between_duplicate_declarations()
    {
        // given — two modules declare OrderPlaced on a Queue-only host, differing only in excluded Bus settings
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnBus(bus => _SetProviderConfig(bus, new PartitionSetting("customer")))
        );
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, MessageLanes.Both, "1")
                .OnBus(bus => _SetProviderConfig(bus, new PartitionSetting("region")))
        );
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(OrderPlaced)}*conflicting*Bus: provider settings {nameof(PartitionSetting)}*");
    }

    [Fact]
    public void should_accept_empty_lane_callbacks_and_keep_null_callback_validation()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1").OnBus(_ => { }).OnQueue(_ => { })
        );
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, MessageLanes.Both, "1"));
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when / then
        provider.GetRequiredService<ConsumerRegistry>().DeclaredRoutes.Should().ContainSingle();

        var nullBus = () =>
            new ServiceCollection().ConfigureMessaging(m =>
                m.Message(OrderPlaced.Topic, MessageLanes.Both).OnBus(null!)
            );
        var nullQueue = () =>
            new ServiceCollection().ConfigureMessaging(m =>
                m.Message(OrderPlaced.Topic, MessageLanes.Both).OnQueue(null!)
            );

        nullBus.Should().Throw<ArgumentNullException>();
        nullQueue.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_reject_excluded_consumer_even_when_filtered_out_by_consume_only()
    {
        // given — OrderPlaced is Queue-only, yet a Bus consumer is registered and excluded by ConsumeOnly
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both);
            messaging.AddConsumer<OrderPlacedBusHandler>();
            messaging.AddConsumer<OrderPlacedQueueHandler>();
        });
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        _AddMessagingHost(services, setup => setup.ConsumeOnly("shipping.order-placed"));
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*billing.order-placed*{nameof(OrderPlaced)}*Bus*Queue*");
    }

    [Theory]
    [InlineData("publish")]
    [InlineData("consume")]
    [InlineData("consume-batch")]
    [InlineData("receive")]
    public void should_reject_explicitly_lane_targeted_middleware_on_excluded_lane_even_under_consume_only(
        string direction
    )
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both);
            messaging.AddConsumer<OrderPlacedQueueHandler>();
        });
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        var builder = services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.ConsumeOnly("shipping.order-placed");
        });

        switch (direction)
        {
            case "publish":
                builder.AddPublishMiddlewareFor<OrderPlacedPublishMiddleware, OrderPlaced>(MessageLane.Bus);
                break;
            case "consume":
                builder.AddConsumeMiddlewareFor<OrderPlacedConsumeMiddleware, OrderPlaced>(MessageLane.Bus);
                break;
            case "consume-batch":
                builder.AddConsumeBatchMiddlewareFor<OrderPlacedBatchMiddleware, OrderPlaced>(MessageLane.Bus);
                break;
            case "receive":
                builder.AddReceiveMiddlewareFor<OrderPlacedReceiveMiddleware, OrderPlaced>(MessageLane.Bus);
                break;
        }

        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build.Should().Throw<InvalidOperationException>().WithMessage($"*{nameof(OrderPlaced)}*Bus*Queue*");
    }

    [Fact]
    public void should_keep_global_and_allowed_lane_middleware_valid_when_contract_is_restricted()
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both);
            messaging.AddConsumer<OrderPlacedQueueHandler>();
        });
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        var builder = services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        builder.AddBusPublishMiddleware<GlobalPublishMiddleware>();
        builder.AddBusConsumeMiddleware<GlobalConsumeMiddleware>();
        builder.AddBusConsumeBatchMiddleware<GlobalBatchMiddleware>();
        builder.AddReceiveMiddleware<OrderPlacedReceiveMiddleware>();
        builder.AddPublishMiddlewareFor<OrderPlacedPublishMiddleware, OrderPlaced>(MessageLane.Queue);
        builder.AddConsumeMiddlewareFor<OrderPlacedConsumeMiddleware, OrderPlaced>(MessageLane.Queue);
        builder.AddReceiveMiddlewareFor<OrderPlacedReceiveMiddleware, OrderPlaced>(MessageLane.Queue);

        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build.Should().NotThrow();
    }

    [Fact]
    public async Task should_keep_an_excluded_lane_out_when_a_module_also_declares_the_topic()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.AddModule<OrderPlacedTopicModule>().Message(OrderPlaced.Topic, MessageLanes.Both)
        );
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        _AddMessagingHost(services, _ => { });
        await using var provider = services.BuildServiceProvider();

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var registry = provider.GetRequiredService<ConsumerRegistry>();

        // then
        registry.TryGetRawMessageName(typeof(OrderPlaced), MessageLane.Queue, out var queueName).Should().BeTrue();
        queueName.Should().Be(_OrderPlacedName);
        registry.TryGetRawMessageName(typeof(OrderPlaced), MessageLane.Bus, out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("declaration", "orders.placed")]
    [InlineData("declaration", "ORDERS.PLACED")]
    [InlineData("consumer", "orders.placed")]
    [InlineData("consumer", "ORDERS.PLACED")]
    public async Task should_reject_another_type_claiming_the_excluded_lanes_prefixed_name(
        string mechanism,
        string conflictingName
    )
    {
        // given — OrderPlaced is Queue-only under prefix "acme"; OtherOrderPlaced tries to claim the excluded Bus name
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderPlaced.Topic, MessageLanes.Both);
            if (string.Equals(mechanism, "declaration", StringComparison.Ordinal))
            {
                messaging.Message(SignalTopic.FromRuntimeName<OtherOrderPlaced>(conflictingName), MessageLanes.Both);
            }
            else if (string.Equals(mechanism, "consumer", StringComparison.Ordinal))
            {
                if (string.Equals(conflictingName, "orders.placed", StringComparison.Ordinal))
                {
                    messaging.AddModule<ClaimingModule>();
                }
                else
                {
                    messaging.AddModule<UpperCaseClaimingModule>();
                }
            }
        });
        _Restrict<OrderPlaced>(services, MessageLane.Queue);
        _AddMessagingHost(services, setup =>
        {
            setup.Options.MessageNamePrefix = "acme";
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(OrderPlaced)}*{nameof(OtherOrderPlaced)}*Bus*");
    }

    [Fact]
    public void should_require_explicit_message_lanes_with_no_overload_or_default_hiding_it()
    {
        // given / when
        var messageMethods = typeof(MessagingContributionBuilder)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(static method =>
                string.Equals(method.Name, nameof(MessagingContributionBuilder.Message), StringComparison.Ordinal)
            )
            .ToArray();

        // then
        var method = messageMethods.Should().ContainSingle().Subject;
        var parameters = method.GetParameters();
        parameters.Should().HaveCount(3);
        parameters[0].Name.Should().Be("topic");
        parameters[0].ParameterType.GetGenericTypeDefinition().Should().Be(typeof(Topic<>));
        parameters[0].IsOptional.Should().BeFalse();
        parameters[1].Name.Should().Be("lanes");
        parameters[1].ParameterType.Should().Be<MessageLanes>();
        parameters[1].IsOptional.Should().BeFalse();
        parameters[1].HasDefaultValue.Should().BeFalse();
        parameters[2].Name.Should().Be("version");
        parameters[2].ParameterType.Should().Be<string>();
        parameters[2].IsOptional.Should().BeTrue();
        parameters[2].DefaultValue.Should().Be(MessageOptions.InitialContractVersion);
    }

    [Theory]
    [InlineData((MessageLanes)0)]
    [InlineData((MessageLanes)(-1))]
    [InlineData((MessageLanes)4)]
    [InlineData((MessageLanes)99)]
    public void should_reject_invalid_message_lanes_including_default_zero(MessageLanes invalidLanes)
    {
        // given
        var services = new ServiceCollection();

        // when
        var declare = () =>
            services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, invalidLanes));

        // then
        declare.Should().Throw<InvalidEnumArgumentException>();
    }

    [Theory]
    [InlineData(MessageLanes.Bus, MessageLanes.Queue)]
    [InlineData(MessageLanes.Queue, MessageLanes.Both)]
    [InlineData(MessageLanes.Bus, MessageLanes.Both)]
    public void should_fail_naming_both_declarations_when_allowed_lanes_differ(
        MessageLanes firstLanes,
        MessageLanes secondLanes
    )
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, firstLanes, "1"));
        services.ConfigureMessaging(messaging => messaging.Message(OrderPlaced.Topic, secondLanes, "1"));
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(OrderPlaced)}*conflicting*MessageLanes.{firstLanes}*MessageLanes.{secondLanes}*");
    }

    [Theory]
    [InlineData(MessageLanes.Queue, MessageLane.Queue, true)]
    [InlineData(MessageLanes.Queue, MessageLane.Queue, false)]
    [InlineData(MessageLanes.Bus, MessageLane.Bus, true)]
    [InlineData(MessageLanes.Bus, MessageLane.Bus, false)]
    public void should_accept_restrict_to_repeating_an_identical_single_lane_in_either_order(
        MessageLanes declaredLanes,
        MessageLane restrictedLane,
        bool restrictFirst
    )
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            if (restrictFirst)
            {
                messaging.RestrictTo<OrderPlaced>(restrictedLane);
                messaging.Message(OrderPlaced.Topic, declaredLanes, "2");
            }
            else
            {
                messaging.Message(OrderPlaced.Topic, declaredLanes, "2");
                messaging.RestrictTo<OrderPlaced>(restrictedLane);
            }
        });
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();

        // then
        routes
            .Select(route => (route.Route.Lane, route.Route.MessageName, route.ContractVersion))
            .Should()
            .BeEquivalentTo([(restrictedLane, _OrderPlacedName, "2")]);
    }

    [Theory]
    [InlineData(MessageLanes.Queue, MessageLane.Bus, true)]
    [InlineData(MessageLanes.Queue, MessageLane.Bus, false)]
    [InlineData(MessageLanes.Bus, MessageLane.Queue, true)]
    [InlineData(MessageLanes.Bus, MessageLane.Queue, false)]
    public void should_reject_restrict_to_switching_a_single_lane_contract_in_either_order(
        MessageLanes declaredLanes,
        MessageLane conflictingRestriction,
        bool restrictFirst
    )
    {
        // given
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            if (restrictFirst)
            {
                messaging.RestrictTo<OrderPlaced>(conflictingRestriction);
                messaging.Message(OrderPlaced.Topic, declaredLanes, "1");
            }
            else
            {
                messaging.Message(OrderPlaced.Topic, declaredLanes, "1");
                messaging.RestrictTo<OrderPlaced>(conflictingRestriction);
            }
        });
        _AddMessagingHost(services);
        using var provider = services.BuildServiceProvider();

        // when
        var build = () => provider.GetRequiredService<ConsumerRegistry>();

        // then
        build
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage($"*{nameof(OrderPlaced)}*MessageLanes.{declaredLanes}*{conflictingRestriction}*");
    }

    [Theory]
    [InlineData(MessageLanes.Queue, MessageLane.Queue, MessageLane.Bus)]
    [InlineData(MessageLanes.Bus, MessageLane.Bus, MessageLane.Queue)]
    public async Task should_enforce_inline_single_lane_routes_excluded_names_and_inert_settings(
        MessageLanes declaredLanes,
        MessageLane allowedLane,
        MessageLane excludedLane
    )
    {
        // given — inline single-lane contract with no RestrictTo<T>, plus a generic name mapping
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderPlaced.Topic, declaredLanes, "2")
                .OnBus(bus =>
                {
                    if (excludedLane == MessageLane.Bus)
                    {
                        bus.RequireRoutingAffinity().WithDeliveryMode(DeliveryMode.Direct).RawPayload();
                        _SetProviderConfig(bus, new FakeClaimCheckContract(1024));
                    }
                })
                .OnQueue(queue =>
                {
                    if (excludedLane == MessageLane.Queue)
                    {
                        queue.RequireRoutingAffinity().WithDeliveryMode(DeliveryMode.Direct).RawPayload();
                        _SetProviderConfig(queue, new FakeClaimCheckContract(1024));
                    }
                })
        );
        _AddMessagingHost(services, _ => { });
        await using var provider = services.BuildServiceProvider();

        // when — bootstrap succeeds with excluded lane settings staying inert
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        var registry = provider.GetRequiredService<ConsumerRegistry>();
        var routes = provider.GetRequiredService<IMessageMetadataRegistry>().GetAll();
        var gate = provider.GetRequiredService<TransportEnvelopeGate>();

        // then
        routes
            .Select(route => (route.Route.Lane, route.Route.MessageName, route.ContractVersion))
            .Should()
            .BeEquivalentTo([(allowedLane, _OrderPlacedName, "2")]);
        registry.TryGetRawMessageName(typeof(OrderPlaced), allowedLane, out var raw).Should().BeTrue();
        raw.Should().Be(_OrderPlacedName);
        registry.TryGetRawMessageName(typeof(OrderPlaced), excludedLane, out _).Should().BeFalse();
        gate.IsRaw(excludedLane, _OrderPlacedName).Should().BeFalse();
    }

    [Fact]
    public async Task should_reject_excluded_consumer_middleware_and_name_collision_for_inline_single_lane_contract()
    {
        // Consumer on excluded lane (even under ConsumeOnly)
        {
            var services = new ServiceCollection();
            services.ConfigureMessaging(messaging =>
            {
                messaging.Message(OrderPlaced.Topic, MessageLanes.Queue);
                messaging.AddConsumer<OrderPlacedBusHandler>();
                messaging.AddConsumer<OrderPlacedQueueHandler>();
            });
            _AddMessagingHost(services, setup => setup.ConsumeOnly("shipping.order-placed"));
            await using var provider = services.BuildServiceProvider();

            var build = () => provider.GetRequiredService<ConsumerRegistry>();
            build
                .Should()
                .Throw<InvalidOperationException>()
                .WithMessage($"*billing.order-placed*{nameof(OrderPlaced)}*Bus*Queue*");
        }

        // Explicitly lane-targeted middleware on excluded lane
        {
            var services = new ServiceCollection();
            services.ConfigureMessaging(messaging =>
            {
                messaging.Message(OrderPlaced.Topic, MessageLanes.Queue);
                messaging.AddConsumer<OrderPlacedQueueHandler>();
            });
            var builder = services.AddHeadlessMessaging(setup =>
            {
                setup.UseInMemory();
                setup.UseProcessLocalInMemoryStorage();
            });
            builder.AddPublishMiddlewareFor<OrderPlacedPublishMiddleware, OrderPlaced>(MessageLane.Bus);
            await using var provider = services.BuildServiceProvider();

            var build = () => provider.GetRequiredService<ConsumerRegistry>();
            build.Should().Throw<InvalidOperationException>().WithMessage($"*{nameof(OrderPlaced)}*Bus*Queue*");
        }

        // Second type claiming excluded lane's prefixed name
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.ConfigureMessaging(messaging =>
            {
                messaging.Message(OrderPlaced.Topic, MessageLanes.Queue);
                messaging.Message(SignalTopic.FromRuntimeName<OtherOrderPlaced>("ORDERS.PLACED"), MessageLanes.Bus);
            });
            _AddMessagingHost(services, setup => setup.Options.MessageNamePrefix = "acme");
            await using var provider = services.BuildServiceProvider();

            var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
            await act.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage($"*{nameof(OrderPlaced)}*{nameof(OtherOrderPlaced)}*Bus*");
        }
    }

    private static void _Restrict<TMessage>(IServiceCollection services, MessageLane allowedLane)
        where TMessage : class => services.ConfigureMessaging(m => m.RestrictTo<TMessage>(allowedLane));

    // A contracts package exposes one declaration method that every module calls, so each call passes the same cached
    // selector delegate and the declarations are identical.
    private static void _DeclareOrderContracts(MessagingContributionBuilder messaging)
    {
        messaging
            .Message(OrderPlaced.Topic, MessageLanes.Both, "2")
            .CorrelateBy(static message => message.OrderId)
            .OnQueue(static queue => queue.RequireRoutingAffinity());
    }

    private static IEnumerable<(MessageLane Lane, DeliveryMode? DeliveryMode)> _DeliveryModes(IServiceProvider provider)
    {
        return provider
            .GetRequiredService<ConsumerRegistry>()
            .DeclaredRoutes.Where(static registration => registration.MessageType == typeof(OrderPlaced))
            .Select(static registration => (registration.Lane, registration.DeliveryMode));
    }

    // Provider packages reach a lane's route through this seam; a record stands in for their settings here.
    private static void _SetProviderConfig<TLane>(TLane lane, object config) =>
        ((IMessageProviderConfigBuilder<OrderPlaced>)lane!).SetMessageProviderConfig(config);

    private static void _AddMessagingHost(
        IServiceCollection services,
        Action<Headless.Messaging.MessagingSetupBuilder>? configure = null
    )
    {
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            configure?.Invoke(setup);
        });
    }

    public sealed record OrderPlaced(string OrderId)
    {
        public static readonly SignalTopic<OrderPlaced> Topic = new(_OrderPlacedName);
    }

    public sealed record OtherOrderPlaced(string OrderId)
    {
        public static readonly SignalTopic<OtherOrderPlaced> Topic = new("OtherOrderPlaced");
    }

    /// <summary>What a generated module adds for a project that declares only the topic.</summary>
    public sealed class OrderPlacedTopicModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) => catalog.AddTopic(OrderPlaced.Topic);
    }

    /// <summary>Consumes another message type under the name <see cref="OrderPlaced"/> owns.</summary>
    public sealed class ClaimingModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) => _AddClaim(catalog, "orders.placed");
    }

    /// <summary><see cref="ClaimingModule"/> with the name in another letter case.</summary>
    public sealed class UpperCaseClaimingModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) => _AddClaim(catalog, "ORDERS.PLACED");
    }

    private static void _AddClaim(MessagingCatalogBuilder catalog, string name)
    {
        catalog.AddTopic(SignalTopic.FromRuntimeName<OtherOrderPlaced>(name));
        catalog.AddBusConsumer<OtherOrderPlacedBusHandler, OtherOrderPlaced>(
            "audit.other-order-placed",
            everyInstance: false,
            static (_, _, _) => ValueTask.FromResult(Result.Success)
        );
    }

    private sealed record PartitionSetting(string Key);

    private sealed record FakeClaimCheckContract(int ThresholdBytes) : IMessageClaimCheckContract;

    [BusConsumer("billing.order-placed")]
    public sealed class OrderPlacedBusHandler : IConsume<OrderPlaced>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<OrderPlaced> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    [QueueConsumer("shipping.order-placed")]
    public sealed class OrderPlacedQueueHandler : IConsume<OrderPlaced>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<OrderPlaced> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    [BusConsumer("audit.other-order-placed")]
    public sealed class OtherOrderPlacedBusHandler : IConsume<OtherOrderPlaced>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<OtherOrderPlaced> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed class OrderPlacedPublishMiddleware : IPublishMiddleware<PublishContext<OrderPlaced>>
    {
        public ValueTask InvokeAsync(
            PublishContext<OrderPlaced> context,
            PublishNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class OrderPlacedConsumeMiddleware : IConsumeMiddleware<ConsumeContext<OrderPlaced>>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext<OrderPlaced> context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class OrderPlacedBatchMiddleware : IConsumeBatchMiddleware<ConsumeBatchContext<OrderPlaced>>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeBatchContext<OrderPlaced> context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class OrderPlacedReceiveMiddleware : IReceiveMiddleware
    {
        public ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken) =>
            next(cancellationToken);
    }

    private sealed class GlobalPublishMiddleware : IPublishMiddleware<PublishContext>
    {
        public ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken) =>
            next(cancellationToken);
    }

    private sealed class GlobalConsumeMiddleware : IConsumeMiddleware<ConsumeContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }

    private sealed class GlobalBatchMiddleware : IConsumeBatchMiddleware<ConsumeBatchContext>
    {
        public ValueTask<Result> InvokeAsync(
            ConsumeBatchContext context,
            ConsumeNext next,
            CancellationToken cancellationToken
        ) => next(cancellationToken);
    }
}
