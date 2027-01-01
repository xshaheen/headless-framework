// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tests.Helpers;

namespace Tests.Configuration;

public sealed class MessagingCapabilityModelTests : TestBase
{
    [Theory]
    [InlineData("order-42")]
    [InlineData("طلب ٤٢")]
    public void should_accept_a_routing_affinity_key_on_a_route_with_no_native_mapping(string key)
    {
        var model = MessagingCapabilityModel.Compose([_Transport("Unmapped", [MessageLane.Queue], true)]);
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal);

        var act = () => model.ValidateRoutingAffinityKey("orders", MessageLane.Queue, key, headers);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("order\n42")]
    [InlineData("order\u000042")]
    public void should_reject_a_blank_or_control_character_routing_affinity_key_on_every_route(string key)
    {
        var model = MessagingCapabilityModel.Compose([_Transport("Unmapped", [MessageLane.Queue], true)]);
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal);

        var act = () => model.ValidateRoutingAffinityKey("orders", MessageLane.Queue, key, headers);

        act.Should()
            .Throw<Exception>()
            .Which.Should()
            .Match(e => e is ArgumentException || e is InvalidOperationException);
    }

    [Fact]
    public async Task should_reject_required_affinity_before_storage_processors_or_clients_start()
    {
        var sideEffects = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(SignalTopic.FromRuntimeName<SharedContract>("orders"), MessageLanes.Bus)
                .OnBus(route => route.RequireRoutingAffinity())
        );
        services.AddHeadlessMessaging(_ => { });
        services.AddMessagingProviderCapabilities(_Transport("Unsupported", [MessageLane.Bus], true));
        services.AddMessagingProviderCapabilities(_Storage("InMemory"));
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            sideEffects++;
            return Substitute.For<IStorageTableNames>();
        });
        services.AddSingleton<IProcessingServer>(_ =>
        {
            sideEffects++;
            return new RecordingProcessingServer();
        });
        services.AddSingleton<IBusTransport>(_ =>
        {
            sideEffects++;
            return Substitute.For<IBusTransport>();
        });
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*affinity*unsupported*");
        sideEffects.Should().Be(0);
    }

    [Theory]
    [InlineData(DeliveryMode.Durable)]
    [InlineData(DeliveryMode.Direct)]
    public async Task should_reject_unknown_keyed_override_before_storage_or_transport_resolution(DeliveryMode mode)
    {
        var sideEffects = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SharedContract>("orders"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(_ => { });
        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Transport(
                "Mapped",
                [MessageLane.Bus],
                true,
                [
                    new MessagingRoutingAffinityRoute(
                        MessageLane.Bus,
                        "orders",
                        new MessagingRoutingAffinityMapping("native-key")
                    ),
                ]
            )
        );
        services.AddMessagingProviderCapabilities(_Storage("InMemory"));
        services.AddSingleton<IDataStorage>(_ =>
        {
            sideEffects++;
            return Substitute.For<IDataStorage>();
        });
        services.AddSingleton<IBusTransport>(_ =>
        {
            sideEffects++;
            return Substitute.For<IBusTransport>();
        });
        await using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IBus>();

        var act = () =>
            bus.PublishAsync(
                SignalTopic.FromRuntimeName<SharedContract>("dynamic-unknown"),
                new SharedContract(),
                new PublishOptions { RoutingAffinityKey = "order-42", DeliveryMode = mode },
                AbortToken
            );

        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*affinity*registered*verified*");
        sideEffects.Should().Be(0);
    }

    [Fact]
    public void should_compose_disjoint_bus_and_queue_contributions_from_same_provider()
    {
        var model = MessagingCapabilityModel.Compose([
            _Transport("Redis", [MessageLane.Bus], independentLaneTopology: true),
            _Transport("Redis", [MessageLane.Queue], independentLaneTopology: true),
            _Storage("InMemory"),
        ]);

        model.Supports(MessageLane.Bus, MessagingProviderRole.Transport).Should().BeTrue();
        model.Supports(MessageLane.Queue, MessagingProviderRole.Transport).Should().BeTrue();
        model.Providers.Should().ContainSingle(provider => provider.Provider == "Redis");
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void should_compose_single_active_consumer_support_only_when_every_transport_contribution_declares_it(
        bool busDeclares,
        bool queueDeclares,
        bool expected
    )
    {
        var model = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Transport(
                "RabbitMQ",
                [MessageLane.Bus],
                supportsIndependentLaneTopology: true,
                supportsSingleActiveConsumer: busDeclares
            ),
            MessagingProviderCapabilities.Transport(
                "RabbitMQ",
                [MessageLane.Queue],
                supportsIndependentLaneTopology: true,
                supportsSingleActiveConsumer: queueDeclares
            ),
            _Storage("InMemory"),
        ]);

        model
            .Providers.Should()
            .ContainSingle(provider => provider.Role == MessagingProviderRole.Transport)
            .Which.SupportsSingleActiveConsumer.Should()
            .Be(expected);
    }

    [Theory]
    [InlineData(false, "Redis", "Redis", "Bus")]
    [InlineData(true, "Redis", "Kafka", "transport provider")]
    public void should_reject_overlapping_or_different_transport_provider_contributions(
        bool differentProvider,
        string firstProvider,
        string secondProvider,
        string expectedMessage
    )
    {
        MessageLane[] secondLanes = differentProvider ? [MessageLane.Queue] : [MessageLane.Bus];

        var act = () =>
            MessagingCapabilityModel.Compose([
                _Transport(firstProvider, [MessageLane.Bus], independentLaneTopology: true),
                _Transport(secondProvider, secondLanes, independentLaneTopology: true),
                _Storage("InMemory"),
            ]);

        act.Should().Throw<MessagingConfigurationException>().WithMessage($"*{expectedMessage}*");
    }

    [Fact]
    public void should_reject_multiple_storage_contributions_deterministically()
    {
        var act = () =>
            MessagingCapabilityModel.Compose([
                _Transport("InMemory", [MessageLane.Bus, MessageLane.Queue], independentLaneTopology: true),
                _Storage("PostgreSql"),
                _Storage("SqlServer"),
            ]);

        act.Should().Throw<MessagingConfigurationException>().WithMessage("*exactly one storage provider*");
    }

    [Theory]
    [InlineData(InboxGuarantee.ProcessLocal, InboxGuarantee.Durable)]
    [InlineData(InboxGuarantee.ProcessLocal, InboxGuarantee.Transactional)]
    [InlineData(InboxGuarantee.Durable, InboxGuarantee.Transactional)]
    public void should_reject_storage_weaker_than_required_inbox_guarantee(
        InboxGuarantee available,
        InboxGuarantee required
    )
    {
        var model = MessagingCapabilityModel.Compose([
            _Transport("Transport", [MessageLane.Bus], independentLaneTopology: true),
            _Storage("TestStorage", available),
        ]);

        var act = () =>
            model.ValidateStartup(
                [new MessageRouteKey(typeof(SharedContract), "orders.changed", MessageLane.Bus)],
                hasDurableConsumers: true,
                minimumInboxGuarantee: required
            );

        act.Should()
            .Throw<MessagingConfigurationException>()
            .WithMessage($"*{required}*TestStorage*{available}*explicitly*");
        model.StorageInboxGuarantee.Should().Be(available);
    }

    [Theory]
    [InlineData(InboxGuarantee.ProcessLocal, InboxGuarantee.ProcessLocal)]
    [InlineData(InboxGuarantee.Durable, InboxGuarantee.ProcessLocal)]
    [InlineData(InboxGuarantee.Transactional, InboxGuarantee.ProcessLocal)]
    [InlineData(InboxGuarantee.Durable, InboxGuarantee.Durable)]
    [InlineData(InboxGuarantee.Transactional, InboxGuarantee.Durable)]
    [InlineData(InboxGuarantee.Transactional, InboxGuarantee.Transactional)]
    public void should_accept_storage_at_or_above_required_inbox_guarantee_and_preserve_declared_capability(
        InboxGuarantee available,
        InboxGuarantee required
    )
    {
        var model = MessagingCapabilityModel.Compose([
            _Transport("Transport", [MessageLane.Bus], independentLaneTopology: true),
            _Storage("TestStorage", available),
        ]);

        model.ValidateStartup(
            [new MessageRouteKey(typeof(SharedContract), "orders.changed", MessageLane.Bus)],
            hasDurableConsumers: true,
            minimumInboxGuarantee: required
        );

        model.StorageInboxGuarantee.Should().Be(available);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(-1, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(int.MaxValue, true)]
    public void should_reject_undefined_required_inbox_guarantee(int required, bool hasDurableConsumers)
    {
        var model = MessagingCapabilityModel.Compose([
            _Transport("Transport", [MessageLane.Bus], independentLaneTopology: true),
            _Storage("TestStorage", InboxGuarantee.Transactional),
        ]);

        var act = () =>
            model.ValidateStartup(
                [new MessageRouteKey(typeof(SharedContract), "orders.changed", MessageLane.Bus)],
                hasDurableConsumers: hasDurableConsumers,
                minimumInboxGuarantee: (InboxGuarantee)required
            );

        act.Should().Throw<ArgumentException>().WithMessage("*minimumInboxGuarantee*");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void should_reject_undefined_declared_inbox_guarantee(int available)
    {
        var act = () => _Storage("TestStorage", (InboxGuarantee)available);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task should_start_with_explicit_durable_dedupe_only_opt_down_and_expose_tier()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.Durable;
            setup.AddConsumer<SharedConsumer>();
        });
        services.AddMessagingProviderCapabilities(
            _Transport("Transport", [MessageLane.Bus], independentLaneTopology: true)
        );
        services.AddMessagingProviderCapabilities(_Storage("PostgreSql", InboxGuarantee.Durable));
        services.RemoveAll<IProcessingServer>();
        services.AddSingleton(Substitute.For<IStorageTableNames>());

        await using var provider = services.BuildServiceProvider();
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();

        await bootstrapper.BootstrapAsync(AbortToken);

        bootstrapper.IsStarted.Should().BeTrue();
        provider
            .GetRequiredService<IMessagingCapabilityModel>()
            .StorageInboxGuarantee.Should()
            .Be(InboxGuarantee.Durable);
    }

    [Theory]
    [InlineData("NATS")]
    [InlineData("RabbitMQ")]
    public void should_reject_same_name_dual_lane_route_when_provider_has_no_independent_topology(string provider)
    {
        var model = MessagingCapabilityModel.Compose([
            _Transport(provider, [MessageLane.Bus, MessageLane.Queue], independentLaneTopology: false),
            _Storage("InMemory"),
        ]);

        var act = () =>
            model.ValidateStartup([
                new MessageRouteKey(typeof(SharedContract), "orders.changed", MessageLane.Bus),
                new MessageRouteKey(typeof(SharedContract), "Orders.Changed", MessageLane.Queue),
            ]);

        act.Should().Throw<MessagingConfigurationException>().WithMessage($"*{provider}*independent*lane*topology*");
    }

    [Theory]
    [InlineData("NATS")]
    [InlineData("RabbitMQ")]
    public void should_reject_cross_contract_name_collision_when_provider_has_no_independent_topology(string provider)
    {
        var model = MessagingCapabilityModel.Compose([
            _Transport(provider, [MessageLane.Bus, MessageLane.Queue], independentLaneTopology: false),
            _Storage("InMemory"),
        ]);

        var act = () =>
            model.ValidateStartup([
                new MessageRouteKey(typeof(SharedContract), "orders.changed", MessageLane.Bus),
                new MessageRouteKey(typeof(OtherContract), "Orders.Changed", MessageLane.Queue),
            ]);

        act.Should().Throw<MessagingConfigurationException>().WithMessage($"*{provider}*independent*lane*topology*");
    }

    [Fact]
    public void should_make_custom_inert_contribution_added_after_messaging_visible_to_the_model()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(_ => { });

        services.AddMessagingProviderCapabilities(
            _Transport("Custom", [MessageLane.Bus], independentLaneTopology: true)
        );

        using var provider = services.BuildServiceProvider();
        var model = provider.GetRequiredService<IMessagingCapabilityModel>();

        model.DeclaredCapabilities.Should().ContainSingle(capability => capability.Provider == "Custom");
    }

    [Fact]
    public async Task should_reject_publisher_only_dual_lane_routes_before_startup_side_effects()
    {
        var storageFactoryCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SharedContract>("orders.changed"), MessageLanes.Both)
        );
        services.AddHeadlessMessaging(_ => { });
        services.AddMessagingProviderCapabilities(
            _Transport("SharedTopology", [MessageLane.Bus, MessageLane.Queue], independentLaneTopology: false)
        );
        services.AddMessagingProviderCapabilities(_Storage("InMemory"));
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            Interlocked.Increment(ref storageFactoryCalls);
            return Substitute.For<IStorageTableNames>();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*SharedTopology*independent*lane*topology*");
        storageFactoryCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_raw_transport_before_middleware_or_transport_side_effects()
    {
        var recorder = new PublishSideEffectRecorder();
        var transport = Substitute.For<IBusTransport>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(recorder);
        var builder = services.AddHeadlessMessaging(_ => { });
        builder.AddBusPublishMiddleware<RecordingPublishMiddleware>();
        services.AddSingleton(transport);

        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IBus));

        await using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IBus>();
        var act = () =>
            bus.PublishAsync(
                SignalTopic.FromRuntimeName<SharedContract>("orders"),
                new SharedContract(),
                new PublishOptions { DeliveryMode = DeliveryMode.Direct },
                cancellationToken: AbortToken
            );

        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*capabilit*AddMessagingProviderCapabilities*");
        recorder.MiddlewareCalls.Should().Be(0);
        _ = transport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_reject_unsupported_queue_before_middleware_or_transport_side_effects()
    {
        var recorder = new PublishSideEffectRecorder();
        var queueTransport = Substitute.For<IQueueTransport>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(recorder);
        var builder = services.AddHeadlessMessaging(_ => { });
        builder.AddPublishMiddlewareFor<RecordingTypedPublishMiddleware, SharedContract>(MessageLane.Bus);
        services.AddMessagingProviderCapabilities(
            _Transport("BusOnly", [MessageLane.Bus], independentLaneTopology: true)
        );
        services.AddSingleton(queueTransport);

        await using var provider = services.BuildServiceProvider();
        var queue = provider.GetRequiredService<IQueue>();
        var act = () =>
            queue.EnqueueAsync(
                SignalTopic.FromRuntimeName<SharedContract>("orders"),
                new SharedContract(),
                new QueueOptions { DeliveryMode = DeliveryMode.Direct },
                cancellationToken: AbortToken
            );

        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Queue*unsupported*");
        recorder.MiddlewareCalls.Should().Be(0);
        _ = queueTransport.DidNotReceiveWithAnyArgs().SendAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_reject_unsupported_outbox_before_resolving_storage_or_running_middleware()
    {
        var storageFactoryCalls = 0;
        var recorder = new PublishSideEffectRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(recorder);
        var builder = services.AddHeadlessMessaging(_ => { });
        builder.AddBusPublishMiddleware<RecordingPublishMiddleware>();
        services.AddMessagingProviderCapabilities(
            _Transport("BusOnly", [MessageLane.Bus], independentLaneTopology: true)
        );
        services.AddSingleton<IDataStorage>(_ =>
        {
            Interlocked.Increment(ref storageFactoryCalls);
            return Substitute.For<IDataStorage>();
        });

        await using var provider = services.BuildServiceProvider();
        var bus = provider.GetRequiredService<IBus>();
        var act = () =>
            bus.PublishAsync(
                SignalTopic.FromRuntimeName<SharedContract>("orders"),
                new SharedContract(),
                new PublishOptions { DeliveryMode = DeliveryMode.Durable },
                AbortToken
            );

        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*storage*capabilit*");
        storageFactoryCalls.Should().Be(0);
        recorder.MiddlewareCalls.Should().Be(0);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_reject_delayed_outbox_before_resolving_storage_or_running_middleware(MessageLane lane)
    {
        var storageFactoryCalls = 0;
        var recorder = new PublishSideEffectRecorder();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(recorder);
        var builder = services.AddHeadlessMessaging(_ => { });
        builder.AddPublishMiddlewareFor<RecordingTypedPublishMiddleware, SharedContract>(lane);
        services.AddMessagingProviderCapabilities(_Transport("Transport", [lane], independentLaneTopology: true));
        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Storage(
                "NoDelayStorage",
                [lane],
                supportsDelayedScheduling: false,
                inboxGuarantee: InboxGuarantee.Transactional
            )
        );
        services.AddSingleton<IDataStorage>(_ =>
        {
            Interlocked.Increment(ref storageFactoryCalls);
            return Substitute.For<IDataStorage>();
        });

        await using var provider = services.BuildServiceProvider();
        Func<Task<PublishReceipt>> act = lane switch
        {
            MessageLane.Bus => () =>
                provider
                    .GetRequiredService<IBus>()
                    .PublishAsync(
                        SignalTopic.FromRuntimeName<SharedContract>("orders"),
                        new SharedContract(),
                        new PublishOptions { Delay = TimeSpan.FromSeconds(1), DeliveryMode = DeliveryMode.Durable },
                        AbortToken
                    ),
            MessageLane.Queue => () =>
                provider
                    .GetRequiredService<IQueue>()
                    .EnqueueAsync(
                        SignalTopic.FromRuntimeName<SharedContract>("orders"),
                        new SharedContract(),
                        new QueueOptions { Delay = TimeSpan.FromSeconds(1), DeliveryMode = DeliveryMode.Durable },
                        AbortToken
                    ),
            _ => throw new ArgumentOutOfRangeException(nameof(lane), lane, "Unknown messaging lane."),
        };

        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*does not support delayed*");
        storageFactoryCalls.Should().Be(0);
        recorder.MiddlewareCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_validate_startup_before_resolving_storage_or_processing_servers()
    {
        var storageFactoryCalls = 0;
        var processingServerFactoryCalls = 0;
        var clientFactoryCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(_ => { });
        services.AddMessagingProviderCapabilities(_Storage("TestStorage"));
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            Interlocked.Increment(ref storageFactoryCalls);
            return Substitute.For<IStorageTableNames>();
        });
        services.AddSingleton<IProcessingServer>(_ =>
        {
            Interlocked.Increment(ref processingServerFactoryCalls);
            return new RecordingProcessingServer();
        });
        services.AddSingleton<IConsumerClientFactory>(_ =>
        {
            Interlocked.Increment(ref clientFactoryCalls);
            return Substitute.For<IConsumerClientFactory>();
        });

        await using var provider = services.BuildServiceProvider();
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        var act = () => bootstrapper.BootstrapAsync(AbortToken);

        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*transport provider*");
        storageFactoryCalls.Should().Be(0);
        processingServerFactoryCalls.Should().Be(0);
        clientFactoryCalls.Should().Be(0);
        bootstrapper.IsStarted.Should().BeFalse();
    }

    [Fact]
    public void should_accept_supported_composition_and_freeze_declared_capabilities()
    {
        var model = MessagingCapabilityModel.Compose([
            _Transport("InMemory", [MessageLane.Bus, MessageLane.Queue], independentLaneTopology: true),
            _Storage("InMemory"),
        ]);

        model.ValidateStartup([
            new MessageRouteKey(typeof(SharedContract), "orders.changed", MessageLane.Bus),
            new MessageRouteKey(typeof(SharedContract), "orders.changed", MessageLane.Queue),
        ]);

        model.Supports(MessageLane.Bus, MessagingProviderRole.Transport).Should().BeTrue();
        model.Supports(MessageLane.Queue, MessagingProviderRole.Storage).Should().BeTrue();
        model.IsFrozen.Should().BeTrue();
    }

    [Fact]
    public void should_reject_a_request_reply_capability_without_the_queue_lane()
    {
        var act = () =>
            MessagingProviderCapabilities.Transport("Broker", [MessageLane.Bus], true, supportsRequestReply: true);

        act.Should().Throw<ArgumentException>().WithMessage("*Queue lane*");
    }

    [Fact]
    public void should_support_request_reply_only_when_every_queue_contribution_declares_it()
    {
        var supported = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Transport("Broker", [MessageLane.Bus], true),
            MessagingProviderCapabilities.Transport("Broker", [MessageLane.Queue], true, supportsRequestReply: true),
        ]);
        var unsupported = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Transport("Broker", [MessageLane.Bus, MessageLane.Queue], true),
        ]);

        supported
            .Providers.Single(x => x.Role == MessagingProviderRole.Transport)
            .SupportsRequestReply.Should()
            .BeTrue("a Bus-only contribution has no say over a Queue-lane property");
        unsupported
            .Providers.Single(x => x.Role == MessagingProviderRole.Transport)
            .SupportsRequestReply.Should()
            .BeFalse();
    }

    [Fact]
    public void should_pass_the_request_reply_gate_when_the_transport_declares_it()
    {
        var model = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Transport(
                "Broker",
                [MessageLane.Bus, MessageLane.Queue],
                true,
                supportsRequestReply: true
            ),
        ]);

        var callerHost = () => model.EnsureRequestReplySupported();
        var responderHost = () => model.EnsureRequestReplySupported("pricing.get-quote");

        callerHost.Should().NotThrow();
        responderHost.Should().NotThrow();
    }

    [Fact]
    public void should_name_the_provider_and_the_responder_when_the_transport_has_no_request_reply_support()
    {
        var model = MessagingCapabilityModel.Compose([
            MessagingProviderCapabilities.Transport("Broker", [MessageLane.Bus, MessageLane.Queue], true),
        ]);

        var callerHost = () => model.EnsureRequestReplySupported();
        var responderHost = () => model.EnsureRequestReplySupported("pricing.get-quote");

        callerHost.Should().Throw<MessagingConfigurationException>().WithMessage("*'Broker'*");
        responderHost.Should().Throw<MessagingConfigurationException>().WithMessage("*'pricing.get-quote'*'Broker'*");
    }

    private static MessagingProviderCapabilities _Transport(
        string provider,
        IReadOnlyCollection<MessageLane> lanes,
        bool independentLaneTopology
    )
    {
        return MessagingProviderCapabilities.Transport(provider, lanes, independentLaneTopology);
    }

    private static MessagingProviderCapabilities _Storage(
        string provider,
        InboxGuarantee inboxGuarantee = InboxGuarantee.Transactional
    )
    {
        return MessagingProviderCapabilities.Storage(
            provider,
            [MessageLane.Bus, MessageLane.Queue],
            supportsDelayedScheduling: true,
            inboxGuarantee: inboxGuarantee
        );
    }

    private sealed record SharedContract
    {
        public static readonly SignalTopic<SharedContract> Topic = new("SharedContract");
    }

    private sealed record OtherContract;

    [BusConsumer("orders-projection")]
    private sealed class SharedConsumer : IConsume<SharedContract>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<SharedContract> context,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(Result.Success);
        }
    }

    private sealed class PublishSideEffectRecorder
    {
        public int MiddlewareCalls;
    }

    private sealed class RecordingPublishMiddleware(PublishSideEffectRecorder recorder)
        : IPublishMiddleware<PublishContext>
    {
        public ValueTask InvokeAsync(PublishContext context, PublishNext next, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref recorder.MiddlewareCalls);
            return next(cancellationToken);
        }
    }

    private sealed class RecordingTypedPublishMiddleware(PublishSideEffectRecorder recorder)
        : IPublishMiddleware<PublishContext<SharedContract>>
    {
        public ValueTask InvokeAsync(
            PublishContext<SharedContract> context,
            PublishNext next,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref recorder.MiddlewareCalls);
            return next(cancellationToken);
        }
    }

    private sealed class RecordingProcessingServer : IProcessingServer
    {
        public ValueTask StartAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
