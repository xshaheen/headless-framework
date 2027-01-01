// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Text.Json;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Kafka;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SetupTests : TestBase
{
    [Theory]
    [InlineData("random", false)]
    [InlineData("unknown", false)]
    [InlineData("consistent_random", true)]
    [InlineData("murmur2", true)]
    public async Task should_snapshot_affinity_support_without_resolving_clients(string partitioner, bool supported)
    {
        var effects = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseKafka(options =>
            {
                options.Servers = "localhost:9092";
                options.MainConfig["partitioner"] = partitioner;
            });
        });
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(SignalTopic.FromRuntimeName<KafkaBusContract>("orders"), MessageLanes.Queue)
                .OnQueue(queue => queue.RequireRoutingAffinity())
        );
        services.AddSingleton<IKafkaProducerProvider>(_ =>
        {
            effects++;
            return Substitute.For<IKafkaProducerProvider>();
        });
        services.AddSingleton<IQueueTransport>(_ =>
        {
            effects++;
            return Substitute.For<IQueueTransport>();
        });
        await using var provider = services.BuildServiceProvider();

        var model = provider.GetRequiredService<IMessagingCapabilityModel>();
        (model.Providers.Single().RoutingAffinityRoutes.Count != 0).Should().Be(supported);
        if (!supported)
        {
            var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
            await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*affinity*unsupported*");
        }

        effects.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_bus_route_before_storage_or_broker_side_effects()
    {
        var storageResolveCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(options =>
        {
            options.UseKafka("localhost:9092");
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(SignalTopic.FromRuntimeName<KafkaBusContract>("orders.changed"), MessageLanes.Both);
            messaging.AddModule<KafkaBusConsumerModule>();
        });
        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            )
        );
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            storageResolveCalls++;
            return new FixedStorageTableNames();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*Kafka*does not support Bus*Supported lanes: Queue*");
        storageResolveCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_accept_message_contract_at_startup_when_transport_carries_only_the_queue()
    {
        // A MessageLanes.Both contract allows either lane, so startup must skip the Bus lane Kafka does not carry.
        // Bootstrap reaches storage only after that validation, and the storage stops it there, before any processor starts.
        var storageResolveCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(options => options.UseKafka("localhost:9092"));
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<KafkaBusContract>("orders.changed"), MessageLanes.Both, "v1")
        );
        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            )
        );
        services.AddSingleton(Substitute.For<IDataStorage>());
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            storageResolveCalls++;
            throw new StorageReachedException();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await act.Should().ThrowAsync<StorageReachedException>();
        storageResolveCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_reject_bus_only_contract_at_startup_when_transport_carries_only_the_queue()
    {
        // An explicit single-lane Bus contract requires the default transport to support Bus even with zero consumers.
        var storageResolveCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(options => options.UseKafka("localhost:9092"));
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<KafkaBusContract>("orders.changed"), MessageLanes.Bus, "v1")
        );
        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            )
        );
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            storageResolveCalls++;
            return new FixedStorageTableNames();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*Kafka*does not support Bus*Supported lanes: Queue*");
        storageResolveCalls.Should().Be(0);
    }

    [Fact]
    public async Task should_skip_optional_bus_announcement_on_kafka_without_creating_topics_or_metadata_capability_cycle()
    {
        var storageResolveCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(static messaging =>
        {
            messaging.OptionalMessage(
                SignalTopic.FromRuntimeName<KafkaBusContract>("framework.optional.changed"),
                MessageLanes.Bus,
                "v1"
            );
            messaging.Message(KafkaQueueContract.Topic, MessageLanes.Queue, "v1");
        });
        services.AddHeadlessMessaging(static options => options.UseKafka("localhost:9092"));
        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            )
        );
        services.AddSingleton(Substitute.For<IDataStorage>());
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            storageResolveCalls++;
            throw new StorageReachedException();
        });

        await using var provider = services.BuildServiceProvider();

        // Optional bus resolution skips without instantiating IBus/IBusTransport or cycling with capabilities.
        OptionalAnnouncementBus.Resolve(provider).Should().BeNull();

        // Host manifest and Kafka topology omit the skipped optional Bus announcement and create no queue for it.
        var section = provider
            .GetServices<IHostManifestSection>()
            .Single(static x => string.Equals(x.Name, "messaging", StringComparison.Ordinal));
        var buffer = new ArrayBufferWriter<byte>();
        await using (var writer = new Utf8JsonWriter(buffer))
        {
            section.Write(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        document
            .RootElement.GetProperty("messages")
            .EnumerateArray()
            .Select(static x => x.GetProperty("name").GetString())
            .Should()
            .Equal("orders.process");

        var metadata = provider.GetRequiredService<IMessageMetadataRegistry>();
        metadata.GetAll().Should().ContainSingle().Which.Route.MessageName.Should().Be("orders.process");
        var topology = TransportTopologyProvisionerSource.BuildTopology(
            provider.GetRequiredService<MethodMatcherCache>(),
            metadata,
            provider.GetRequiredService<IMessagingCapabilityModel>()
        );
        topology.Messages.Should().Equal(new TopologyMessage("orders.process", MessageLane.Queue));
        KafkaTopologyProvisioner.Topics(topology).Select(static t => t.Name).Should().Equal("orders.process");

        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await act.Should().ThrowAsync<StorageReachedException>();
        storageResolveCalls.Should().Be(1);
    }

    [Fact]
    public async Task should_reject_kafka_startup_when_explicit_bus_contract_duplicates_optional_announcement()
    {
        var storageResolveCalls = 0;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(static options => options.UseKafka("localhost:9092"));
        services.ConfigureMessaging(static messaging =>
        {
            messaging.OptionalMessage(
                SignalTopic.FromRuntimeName<KafkaBusContract>("framework.optional.changed"),
                MessageLanes.Bus,
                "v1"
            );
            messaging.Message(
                SignalTopic.FromRuntimeName<KafkaBusContract>("framework.optional.changed"),
                MessageLanes.Bus,
                "v1"
            );
        });
        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Storage(
                "TestStorage",
                [MessageLane.Bus, MessageLane.Queue],
                supportsDelayedScheduling: true,
                inboxGuarantee: InboxGuarantee.Transactional
            )
        );
        services.AddSingleton<IStorageTableNames>(_ =>
        {
            storageResolveCalls++;
            return new FixedStorageTableNames();
        });

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        await act.Should()
            .ThrowAsync<MessagingConfigurationException>()
            .WithMessage("*Kafka*does not support Bus*Supported lanes: Queue*");
        storageResolveCalls.Should().Be(0);
    }

    [Fact]
    public void should_register_services_when_use_kafka_with_bootstrap_servers()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddHeadlessMessaging(options => options.UseKafka("localhost:9092"));

        var provider = services.BuildServiceProvider();

        // then
        provider.GetService<IQueueTransport>().Should().BeOfType<KafkaTransport>();
        provider.GetService<IConsumerClientFactory>().Should().NotBeNull();
        provider.GetService<IConsumerClientFactory>().Should().BeOfType<KafkaConsumerClientFactory>();
        provider.GetService<IKafkaProducerProvider>().Should().NotBeNull();
        provider.GetService<IKafkaProducerProvider>().Should().BeOfType<KafkaProducerProvider>();
    }

    [Fact]
    public void should_configure_options_when_use_kafka_with_configure_action()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddHeadlessMessaging(options =>
        {
            options.UseKafka(opt =>
            {
                opt.Servers = "broker1:9092,broker2:9092";
                opt.MainConfig["linger.ms"] = "20";
            });
        });

        var provider = services.BuildServiceProvider();
        var kafkaOptions = provider.GetRequiredService<IOptions<KafkaMessagingOptions>>().Value;

        // then
        kafkaOptions.Servers.Should().Be("broker1:9092,broker2:9092");
        kafkaOptions.MainConfig.Should().ContainKey("linger.ms").WhoseValue.Should().Be("20");
    }

    [Fact]
    public void should_throw_when_use_kafka_configure_is_null()
    {
        // given
        var services = new ServiceCollection();

        // when
        var act = () =>
            services.AddHeadlessMessaging(options => options.UseKafka((Action<KafkaMessagingOptions>)null!));

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_register_message_queue_marker_service_when_use_kafka()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddHeadlessMessaging(options => options.UseKafka("localhost:9092"));

        var provider = services.BuildServiceProvider();
        var marker = provider.GetService<MessageQueueMarkerService>();

        // then
        marker.Should().NotBeNull();
        marker!.Name.Should().Be("Kafka");
    }

    [Fact]
    public void should_register_as_singletons_when_use_kafka()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddHeadlessMessaging(options => options.UseKafka("localhost:9092"));

        var provider = services.BuildServiceProvider();

        // when
        var producers1 = provider.GetService<IKafkaProducerProvider>();
        var producers2 = provider.GetService<IKafkaProducerProvider>();

        // then
        producers1.Should().BeSameAs(producers2);
    }

    [Fact]
    public async Task should_offer_the_topics_as_one_kafka_topology_resource_when_use_kafka()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(options => options.UseKafka("localhost:9092"));
        await using var provider = services.BuildServiceProvider();

        // when
        var resources = new List<Headless.Hosting.IResourceProvisioner>();
        foreach (var source in provider.GetServices<Headless.Hosting.IResourceProvisionerSource>())
        {
            resources.AddRange(await source.GetProvisionersAsync(AbortToken));
        }

        // then — one resource, which gates readiness rather than failing the start
        provider.GetServices<ITransportTopologyProvisioner>().Should().ContainSingle();
        var topology = resources.Should().ContainSingle(r => r.Kind == SetupMessagingKafka.TopologyResourceKind).Which;
        topology.Name.Should().Be("topology");
        topology.StartupCheck.Should().Be(Headless.Hosting.ResourceStartupCheck.GateReadiness);
        topology.CanPurge.Should().BeTrue();
        topology.CanDelete.Should().BeTrue();
    }

    private sealed record KafkaBusContract;

    private sealed record KafkaQueueContract
    {
        public static readonly SignalTopic<KafkaQueueContract> Topic = new("orders.process");
    }

    // A Bus consumer is what puts a message on the Bus lane, which Kafka does not have.
    private sealed class KafkaBusConsumer : IConsume<KafkaBusContract>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<KafkaBusContract> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed class KafkaBusConsumerModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddBusConsumer<KafkaBusConsumer, KafkaBusContract>(
                "tests.kafka.bus-consumer",
                everyInstance: false,
                static (_, _, _) => ValueTask.FromResult(Result.Success)
            );
    }

    private sealed class StorageReachedException : Exception;

    private sealed class FixedStorageTableNames : IStorageTableNames
    {
        public string GetPublishedTableName() => "published";

        public string GetReceivedTableName() => "received";
    }
}
