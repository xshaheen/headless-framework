// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tests.Registration;

namespace Tests.Transport;

/// <summary>
/// A transport's <see cref="ITransportTopologyProvisioner"/> as a provisioned resource: one resource per transport, fed the
/// topology the registered consumers and messages describe.
/// </summary>
public sealed class TransportTopologyProvisionerTests : TestBase
{
    [Fact]
    public async Task should_offer_one_resource_per_provisioner_and_pass_it_the_registered_topology()
    {
        // given
        var provisioner = new RecordingProvisioner();
        await using var provider = _Build(provisioner);

        // when
        var resource = (await _ResourcesAsync(provider)).Should().ContainSingle().Which;
        await resource.ProvisionAsync(AbortToken);

        // then
        resource.Kind.Should().Be("Recording");
        resource.Name.Should().Be("topology");
        var topology = provisioner.Calls.Should().ContainSingle().Which.Topology;
        // A Bus subscription is the consumer identity; a Queue subscription is the message it consumes.
        topology
            .Subscriptions.Where(s => s.Lane == MessageLane.Bus)
            .Select(s => (s.SubscriptionName, s.Kind))
            .Should()
            .BeEquivalentTo([
                (TestConsumers.InvoiceProjection, ConsumerSubscriptionKind.Competing),
                (TestConsumers.PriceCache, ConsumerSubscriptionKind.EveryInstance),
            ]);
        var queue = topology.Subscriptions.Should().ContainSingle(s => s.Lane == MessageLane.Queue).Which;
        queue.MessageNames.Should().Equal(queue.SubscriptionName);
        topology.Subscriptions.Should().AllSatisfy(s => s.MessageNames.Should().NotBeEmpty());
    }

    [Fact]
    public async Task should_report_the_provisioner_capabilities_with_purge_and_delete_supported_by_default()
    {
        await using var defaults = _Build(new RecordingProvisioner());
        await using var limited = _Build(new LimitedProvisioner());

        var supported = (await _ResourcesAsync(defaults)).Single();
        var unsupported = (await _ResourcesAsync(limited)).Single();

        supported.CanPurge.Should().BeTrue();
        supported.CanDelete.Should().BeTrue();
        unsupported.CanPurge.Should().BeFalse();
        unsupported.CanDelete.Should().BeFalse();
    }

    [Fact]
    public async Task should_route_every_operation_to_the_provisioner()
    {
        var provisioner = new RecordingProvisioner();
        await using var provider = _Build(provisioner);
        var resource = (await _ResourcesAsync(provider)).Single();

        await resource.VerifyAsync(AbortToken);
        await resource.PurgeAsync(AbortToken);
        await resource.DeleteAsync(AbortToken);
        var status = await resource.GetStatusAsync(AbortToken);

        provisioner.Calls.Select(c => c.Operation).Should().Equal("verify", "purge", "delete", "status");
        status.Should().ContainSingle().Which.Key.Should().Be("queues");
    }

    [Fact]
    public async Task should_offer_no_topology_resource_without_a_provisioner()
    {
        await using var provider = _Build(provisioner: null);

        (await _ResourcesAsync(provider)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_ask_for_a_single_active_consumer_only_for_a_sequential_competing_subscription(
        bool transportSupportsIt
    )
    {
        // given: a sequential competing consumer beside an every-instance consumer and a queue consumer that are not
        var provisioner = new RecordingProvisioner();
        await using var provider = _Build(
            provisioner,
            setup => setup.Tune(TestConsumers.InvoiceProjection, consumer => consumer.Sequential()),
            services => _ReplaceTransportCapability(services, transportSupportsIt)
        );

        // when
        await (await _ResourcesAsync(provider)).Single().ProvisionAsync(AbortToken);

        // then
        string[] expected = transportSupportsIt ? [TestConsumers.InvoiceProjection] : [];
        var topology = provisioner.Calls.Should().ContainSingle().Which.Topology;
        topology
            .Subscriptions.Where(s => s.SingleActiveConsumer)
            .Select(s => s.SubscriptionName)
            .Should()
            .Equal(expected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_plan_only_allowed_default_routes_and_keep_named_transport_topology_subscription_only(
        bool useInlineSingleLanes
    )
    {
        // given — Queue-only, Bus-only publisher (zero consumers), and Both contracts, plus a named transport
        // with one bound consumer and its own topology provisioner
        var defaultProvisioner = new RecordingProvisioner();
        var namedProvisioner = new RecordingProvisioner();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HostControlProbe>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITransportTopologyProvisioner>(defaultProvisioner));
        services.ConfigureMessaging(messaging =>
        {
            if (useInlineSingleLanes)
            {
                messaging.Message(QueueOnlyWork.Topic, MessageLanes.Queue);
                messaging.Message(BusOnlyAnnouncement.Topic, MessageLanes.Bus);
            }
            else
            {
                messaging.Message(QueueOnlyWork.Topic, MessageLanes.Both);
                messaging.RestrictTo<QueueOnlyWork>(MessageLane.Queue);

                messaging.Message(BusOnlyAnnouncement.Topic, MessageLanes.Both);
                messaging.RestrictTo<BusOnlyAnnouncement>(MessageLane.Bus);
            }

            messaging.Message(UnrestrictedEvent.Topic, MessageLanes.Both);
            messaging.AddModule<BillingModule>();
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddTransport("partner").UseInMemory();
            setup.Tune(TestConsumers.InvoiceProjection, consumer => consumer.Transport("partner"));
        });
        services.AddKeyedSingleton<ITransportTopologyProvisioner>("partner", namedProvisioner);

        await using var provider = services.BuildServiceProvider();

        // when
        var resources = await _ResourcesAsync(provider);
        foreach (var resource in resources)
        {
            await resource.ProvisionAsync(AbortToken);
        }

        // then — default transport gets only allowed routes (Bus-only has Bus, Queue-only has Queue, unrestricted has both)
        var defaultTopology = defaultProvisioner.Calls.Should().ContainSingle().Which.Topology;
        defaultTopology
            .Messages.Should()
            .BeEquivalentTo([
                new TopologyMessage("events.announced", MessageLane.Bus),
                new TopologyMessage("orders.placed", MessageLane.Bus),
                new TopologyMessage("orders.placed", MessageLane.Queue),
                new TopologyMessage("workers.run", MessageLane.Queue),
            ]);
        defaultTopology.Subscriptions.Should().BeEmpty("the only consumer is bound to the named transport");

        // and the named transport gets ONLY its bound subscription, never manufacturing publishing resources
        var namedTopology = namedProvisioner.Calls.Should().ContainSingle().Which.Topology;
        namedTopology.Messages.Should().BeEmpty();
        namedTopology
            .Subscriptions.Should()
            .ContainSingle()
            .Which.SubscriptionName.Should()
            .Be(TestConsumers.InvoiceProjection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_startup_when_default_transport_lacks_explicitly_selected_lane_even_with_named_dual_lane_transport(
        bool useInlineSingleLane
    )
    {
        // given — Queue-only default transport (Kafka-shaped) beside a dual-lane named transport, with a Bus-only contract
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
        {
            if (useInlineSingleLane)
            {
                messaging.Message(BusOnlyAnnouncement.Topic, MessageLanes.Bus);
            }
            else
            {
                messaging.Message(BusOnlyAnnouncement.Topic, MessageLanes.Both);
                messaging.RestrictTo<BusOnlyAnnouncement>(MessageLane.Bus);
            }
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddTransport("rabbit").UseInMemory();
        });
        _ReplaceTransportCapabilities(services, "Kafka", [MessageLane.Queue]);

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*Kafka*");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_allow_unrestricted_contract_on_queue_only_default_and_not_fail_unrelated_queue_only_named_transport(
        bool useInlineSingleLane
    )
    {
        // given — dual-lane default transport + Queue-only named transport ("kafka"), with a Bus-only contract
        // (zero consumers on "kafka") and an explicit Both contract
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
        {
            if (useInlineSingleLane)
            {
                messaging.Message(BusOnlyAnnouncement.Topic, MessageLanes.Bus);
            }
            else
            {
                messaging.Message(BusOnlyAnnouncement.Topic, MessageLanes.Both);
                messaging.RestrictTo<BusOnlyAnnouncement>(MessageLane.Bus);
            }

            messaging.Message(UnrestrictedEvent.Topic, MessageLanes.Both);
        });
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddTransport("kafka").UseInMemory();
        });
        _ReplaceNamedTransportCapabilities(services, "kafka", "Kafka", [MessageLane.Queue]);

        await using var provider = services.BuildServiceProvider();

        // when — startup succeeds (no blanket failure on unrelated named transport)
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // and an actual keyed Bus send through "kafka" still fails at "kafka"'s capability gate
        var kafkaBus = provider.GetRequiredKeyedService<IBus>("kafka");
        var sendOnKafka = () =>
            kafkaBus.PublishAsync(BusOnlyAnnouncement.Topic, new BusOnlyAnnouncement("a1"), AbortToken);
        await sendOnKafka.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*Kafka*");

        // while publishing on the default Bus and enqueueing the unrestricted contract still work
        var defaultBus = provider.GetRequiredService<IBus>();
        var defaultQueue = provider.GetRequiredService<IQueue>();
        (await defaultBus.PublishAsync(BusOnlyAnnouncement.Topic, new BusOnlyAnnouncement("a2"), AbortToken))
            .MessageId.Should()
            .NotBeNull();
        (await defaultQueue.EnqueueAsync(UnrestrictedEvent.Topic, new UnrestrictedEvent("o1"), AbortToken))
            .MessageId.Should()
            .NotBeNull();
    }

    [Fact]
    public async Task should_fail_startup_when_a_bound_consumer_requires_a_lane_its_named_transport_lacks()
    {
        // given — dual-lane default transport, Queue-only named transport "kafka", and a Bus consumer bound to "kafka"
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HostControlProbe>();
        services.ConfigureMessaging(messaging => messaging.AddModule<BillingModule>());
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddTransport("kafka").UseInMemory();
            setup.Tune(TestConsumers.InvoiceProjection, consumer => consumer.Transport("kafka"));
        });
        _ReplaceNamedTransportCapabilities(services, "kafka", "Kafka", [MessageLane.Queue]);

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*Kafka*");
    }

    [Fact]
    public async Task should_allow_unrestricted_contracts_on_a_queue_only_default_transport()
    {
        // given — Queue-only default transport with an explicit Both contract (no RestrictTo)
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging => messaging.Message(UnrestrictedEvent.Topic, MessageLanes.Both));
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        _ReplaceTransportCapabilities(services, "Kafka", [MessageLane.Queue]);

        await using var provider = services.BuildServiceProvider();

        // when / then
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
    }

    private static void _ReplaceTransportCapabilities(
        IServiceCollection services,
        string providerName,
        MessageLane[] lanes
    )
    {
        var declared = services
            .Where(static d =>
                !d.IsKeyedService
                && d.ServiceType == typeof(MessagingProviderCapabilities)
                && d.ImplementationInstance is MessagingProviderCapabilities { Role: MessagingProviderRole.Transport }
            )
            .ToList();
        foreach (var descriptor in declared)
        {
            services.Remove(descriptor);
        }

        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Transport(providerName, lanes, supportsIndependentLaneTopology: true)
        );
    }

    private static void _ReplaceNamedTransportCapabilities(
        IServiceCollection services,
        string transportName,
        string providerName,
        MessageLane[] lanes
    )
    {
        var declared = services
            .Where(d =>
                d.IsKeyedService
                && Equals(d.ServiceKey, transportName)
                && d.ServiceType == typeof(MessagingProviderCapabilities)
                && d.KeyedImplementationInstance
                    is MessagingProviderCapabilities { Role: MessagingProviderRole.Transport }
            )
            .ToList();
        foreach (var descriptor in declared)
        {
            services.Remove(descriptor);
        }

        services.AddKeyedSingleton(
            transportName,
            MessagingProviderCapabilities.Transport(providerName, lanes, supportsIndependentLaneTopology: true)
        );
    }

    private sealed record QueueOnlyWork(string Id)
    {
        public static readonly SignalTopic<QueueOnlyWork> Topic = new("workers.run");
    }

    private sealed record BusOnlyAnnouncement(string Id)
    {
        public static readonly SignalTopic<BusOnlyAnnouncement> Topic = new("events.announced");
    }

    private sealed record UnrestrictedEvent(string Id)
    {
        public static readonly SignalTopic<UnrestrictedEvent> Topic = new("orders.placed");
    }

    // Stands in for a transport that declares a single active consumer, which the in-memory transport does not.
    private static void _ReplaceTransportCapability(IServiceCollection services, bool supportsSingleActiveConsumer)
    {
        var declared = services
            .Where(static d =>
                d.ServiceType == typeof(MessagingProviderCapabilities)
                && d.ImplementationInstance is MessagingProviderCapabilities { Role: MessagingProviderRole.Transport }
            )
            .ToList();
        foreach (var descriptor in declared)
        {
            services.Remove(descriptor);
        }

        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Transport(
                "InMemory",
                [MessageLane.Bus, MessageLane.Queue],
                supportsIndependentLaneTopology: true,
                supportsEveryInstance: true,
                supportsRequestReply: true,
                supportsSingleActiveConsumer: supportsSingleActiveConsumer
            )
        );
    }

    private static ServiceProvider _Build(
        RecordingProvisioner? provisioner,
        Action<MessagingSetupBuilder>? configure = null,
        Action<IServiceCollection>? configureServices = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<HostControlProbe>();

        if (provisioner is not null)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ITransportTopologyProvisioner>(provisioner));
        }

        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.AddModule<BillingModule>().AddModule<BillingPriceCacheModule>().AddModule<BillingQueueModule>();
            configure?.Invoke(setup);
        });
        configureServices?.Invoke(services);

        return services.BuildServiceProvider();
    }

    // Only the transport topology resources: the in-memory storage registers none of its own.
    private static async Task<List<IResourceProvisioner>> _ResourcesAsync(IServiceProvider provider)
    {
        var resources = new List<IResourceProvisioner>();

        foreach (var source in provider.GetServices<IResourceProvisionerSource>())
        {
            resources.AddRange(await source.GetProvisionersAsync(AbortToken));
        }

        return resources;
    }

    private class RecordingProvisioner : ITransportTopologyProvisioner
    {
        public List<(string Operation, MessagingTopology Topology)> Calls { get; } = [];

        public string Kind => "Recording";

        public Task ProvisionAsync(MessagingTopology topology, CancellationToken cancellationToken) =>
            _Record("provision", topology);

        public Task VerifyAsync(MessagingTopology topology, CancellationToken cancellationToken) =>
            _Record("verify", topology);

        public Task PurgeAsync(MessagingTopology topology, CancellationToken cancellationToken) =>
            _Record("purge", topology);

        public Task DeleteAsync(MessagingTopology topology, CancellationToken cancellationToken) =>
            _Record("delete", topology);

        public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(
            MessagingTopology topology,
            CancellationToken cancellationToken
        )
        {
            await _Record("status", topology);

            return [new("queues", "3")];
        }

        private Task _Record(string operation, MessagingTopology topology)
        {
            Calls.Add((operation, topology));

            return Task.CompletedTask;
        }
    }

    // Re-implements the interface so the capability flags override the defaults the base class inherits.
    private sealed class LimitedProvisioner : RecordingProvisioner, ITransportTopologyProvisioner
    {
        public bool CanPurge => false;

        public bool CanDelete => false;
    }
}
