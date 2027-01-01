// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Text.Json;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tests.Registration;

namespace Tests.Transport;

/// <summary>
/// Verifies optional Bus-only framework announcements across startup validation, topology provisioning, host manifest
/// (<c>describe</c>), runtime lane guards, and <see cref="OptionalAnnouncementBus"/> resolution.
/// </summary>
public sealed class OptionalBusAnnouncementTests : TestBase
{
    private const string _OptionalName = "framework.optional.changed";
    private const string _ExplicitQueueName = "app.work.run";

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task should_skip_optional_bus_announcement_on_queue_only_default_for_startup_topology_describe_and_bus_resolution_even_with_named_bus(
        bool registerContributionAfterMessaging,
        bool removeUnkeyedBusTransport
    )
    {
        // given — Queue-only default transport beside a dual-lane named Bus transport
        var defaultProvisioner = new RecordingProvisioner();
        var namedProvisioner = new RecordingProvisioner();
        var services = new ServiceCollection();
        services.AddLogging();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITransportTopologyProvisioner>(defaultProvisioner));

        void registerContracts()
        {
            services.ConfigureMessaging(static messaging =>
            {
                messaging.OptionalMessage(OptionalAnnouncement.Topic, MessageLanes.Bus, "1");
                messaging.Message(ExplicitQueueWork.Topic, MessageLanes.Queue, "1");
            });
        }

        if (!registerContributionAfterMessaging)
        {
            registerContracts();
        }

        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddTransport("bus").UseInMemory();
        });
        _ConfigureQueueOnlyDefaultTransport(services, removeUnkeyedBusTransport);
        services.AddKeyedSingleton<ITransportTopologyProvisioner>("bus", namedProvisioner);

        if (registerContributionAfterMessaging)
        {
            registerContracts();
        }

        await using var provider = services.BuildServiceProvider();

        // when — startup, topology, manifest, and optional bus resolution all run
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        foreach (var resource in await _TopologyResourcesAsync(provider))
        {
            await resource.ProvisionAsync(AbortToken);
        }

        var described = _Describe(provider);

        // then — optional announcement is absent from default topology and describe (and creates no Queue)
        var defaultTopology = defaultProvisioner.Calls.Should().ContainSingle().Which;
        defaultTopology.Messages.Should().BeEquivalentTo([new TopologyMessage(_ExplicitQueueName, MessageLane.Queue)]);
        defaultTopology.Subscriptions.Should().BeEmpty();

        var namedTopology = namedProvisioner.Calls.Should().ContainSingle().Which;
        namedTopology.Messages.Should().BeEmpty();

        var describedNames = described
            .GetProperty("messages")
            .EnumerateArray()
            .Select(static x => x.GetProperty("name").GetString())
            .ToArray();
        describedNames.Should().Equal(_ExplicitQueueName);

        OptionalAnnouncementBus.Resolve(provider).Should().BeNull();

        // and the contract remains Bus-only: enqueueing it on Queue still fails lane policy
        var queue = provider.GetRequiredService<IQueue>();
        var enqueueOptional = () =>
            queue.EnqueueAsync(OptionalAnnouncement.Topic, new OptionalAnnouncement("a1"), AbortToken);
        await enqueueOptional
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*{nameof(OptionalAnnouncement)}*Queue*Bus*");
    }

    [Fact]
    public async Task should_keep_optional_bus_announcement_bus_only_on_bus_capable_default()
    {
        // given
        var provisioner = new RecordingProvisioner();
        var services = new ServiceCollection();
        services.AddLogging();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITransportTopologyProvisioner>(provisioner));
        services.ConfigureMessaging(static messaging =>
            messaging.OptionalMessage(OptionalAnnouncement.Topic, MessageLanes.Bus, "1")
        );
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });

        await using var provider = services.BuildServiceProvider();

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        foreach (var resource in await _TopologyResourcesAsync(provider))
        {
            await resource.ProvisionAsync(AbortToken);
        }

        var described = _Describe(provider);

        // then — Bus route is active in topology and describe, and no Queue route exists
        provisioner
            .Calls.Should()
            .ContainSingle()
            .Which.Messages.Should()
            .BeEquivalentTo([new TopologyMessage(_OptionalName, MessageLane.Bus)]);

        var message = described
            .GetProperty("messages")
            .EnumerateArray()
            .Should()
            .ContainSingle(static x => x.GetProperty("name").GetString() == _OptionalName)
            .Subject;
        message
            .GetProperty("lanes")
            .EnumerateArray()
            .Select(static x => x.GetProperty("lane").GetString())
            .Should()
            .Equal("bus");

        OptionalAnnouncementBus.Resolve(provider).Should().NotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_fail_startup_when_explicit_user_bus_contract_matches_optional_announcement_in_either_order(
        bool explicitFirst
    )
    {
        // given — matching duplicate explicit declaration must upgrade the contract to required
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
        {
            if (explicitFirst)
            {
                messaging.Message(OptionalAnnouncement.Topic, MessageLanes.Bus, "1");
                messaging.OptionalMessage(OptionalAnnouncement.Topic, MessageLanes.Bus, "1");
            }
            else
            {
                messaging.OptionalMessage(OptionalAnnouncement.Topic, MessageLanes.Bus, "1");
                messaging.Message(OptionalAnnouncement.Topic, MessageLanes.Bus, "1");
            }
        });
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddTransport("bus").UseInMemory();
        });
        _ConfigureQueueOnlyDefaultTransport(services, removeUnkeyedBusTransport: true);

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*QueueOnly*");
    }

    [Fact]
    public async Task should_fail_startup_when_host_restricts_optional_announcement_to_bus_on_queue_only_default()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(static messaging =>
        {
            messaging.OptionalMessage(OptionalAnnouncement.Topic, MessageLanes.Bus, "1");
            messaging.RestrictTo<OptionalAnnouncement>(MessageLane.Bus);
        });
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        _ConfigureQueueOnlyDefaultTransport(services, removeUnkeyedBusTransport: true);

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*QueueOnly*");
    }

    [Fact]
    public async Task should_fail_startup_when_bus_consumer_subscribes_to_optional_announcement_on_queue_only_default()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(static messaging =>
        {
            messaging.OptionalMessage(OptionalAnnouncement.Topic, MessageLanes.Bus, "1");
            messaging.AddModule<OptionalAnnouncementConsumerModule>();
        });
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        _ConfigureQueueOnlyDefaultTransport(services, removeUnkeyedBusTransport: true);

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*QueueOnly*");
    }

    [Fact]
    public async Task should_return_null_optional_bus_even_when_capability_model_disables_bus_without_removing_transport_descriptor()
    {
        // given — capability model declares Queue-only even though InMemory left an IBusTransport descriptor behind
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        _ConfigureQueueOnlyDefaultTransport(services, removeUnkeyedBusTransport: false);

        await using var provider = services.BuildServiceProvider();

        // when / then
        OptionalAnnouncementBus.Resolve(provider).Should().BeNull();
    }

    [Fact]
    public async Task should_preserve_manual_ibus_registration_when_headless_messaging_is_absent()
    {
        // given — manual IBus registered directly without AddHeadlessMessaging
        var manualBus = Substitute.For<IBus>();
        var services = new ServiceCollection();
        services.AddSingleton(manualBus);

        await using var provider = services.BuildServiceProvider();

        // when / then
        OptionalAnnouncementBus.Resolve(provider).Should().BeSameAs(manualBus);
    }

    private static void _ConfigureQueueOnlyDefaultTransport(IServiceCollection services, bool removeUnkeyedBusTransport)
    {
        var transportCapabilities = services
            .Where(static d =>
                !d.IsKeyedService
                && d.ServiceType == typeof(MessagingProviderCapabilities)
                && d.ImplementationInstance is MessagingProviderCapabilities { Role: MessagingProviderRole.Transport }
            )
            .ToList();
        foreach (var descriptor in transportCapabilities)
        {
            services.Remove(descriptor);
        }

        if (removeUnkeyedBusTransport)
        {
            var busTransports = services
                .Where(static d => !d.IsKeyedService && d.ServiceType == typeof(IBusTransport))
                .ToList();
            foreach (var descriptor in busTransports)
            {
                services.Remove(descriptor);
            }
        }

        // Mirrors Kafka's capability factory, which reads IMessageMetadataRegistry to prove no DI cycle occurs.
        services.AddMessagingProviderCapabilities(static sp =>
        {
            _ = sp.GetRequiredService<IMessageMetadataRegistry>().GetAll();
            return MessagingProviderCapabilities.Transport(
                "QueueOnly",
                [MessageLane.Queue],
                supportsIndependentLaneTopology: false
            );
        });
    }

    private static async Task<List<IResourceProvisioner>> _TopologyResourcesAsync(IServiceProvider provider)
    {
        var resources = new List<IResourceProvisioner>();
        foreach (var source in provider.GetServices<IResourceProvisionerSource>())
        {
            resources.AddRange(await source.GetProvisionersAsync(AbortToken));
        }

        return resources;
    }

    private static JsonElement _Describe(IServiceProvider provider)
    {
        var section = provider
            .GetServices<IHostManifestSection>()
            .Should()
            .ContainSingle(static x => x.Name == "messaging")
            .Subject;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            section.Write(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private sealed record OptionalAnnouncement(string Id)
    {
        public static readonly SignalTopic<OptionalAnnouncement> Topic = new("framework.optional.changed");
    }

    private sealed record ExplicitQueueWork(string Id)
    {
        public static readonly SignalTopic<ExplicitQueueWork> Topic = new("app.work.run");
    }

    private sealed class OptionalAnnouncementConsumer : IConsume<OptionalAnnouncement>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<OptionalAnnouncement> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    private sealed class OptionalAnnouncementConsumerModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(OptionalAnnouncement.Topic);

            catalog.AddBusConsumer<OptionalAnnouncementConsumer, OptionalAnnouncement>(
                "tests.optional-announcement.watcher",
                everyInstance: true,
                TestConsumers.Dispatch<OptionalAnnouncementConsumer, OptionalAnnouncement>()
            );
        }
    }

    private sealed class RecordingProvisioner : ITransportTopologyProvisioner
    {
        public List<MessagingTopology> Calls { get; } = [];

        public string Kind => "Recording";

        public Task ProvisionAsync(MessagingTopology topology, CancellationToken cancellationToken)
        {
            Calls.Add(topology);
            return Task.CompletedTask;
        }

        public Task VerifyAsync(MessagingTopology topology, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task PurgeAsync(MessagingTopology topology, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteAsync(MessagingTopology topology, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(
            MessagingTopology topology,
            CancellationToken cancellationToken
        ) => Task.FromResult<IReadOnlyList<KeyValuePair<string, string>>>([]);
    }
}
