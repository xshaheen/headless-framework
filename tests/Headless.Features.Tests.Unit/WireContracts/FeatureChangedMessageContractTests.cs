// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Text.Json;
using Headless.Caching;
using Headless.Context;
using Headless.Features;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TestAssemblyMessagingModule = Headless.Features.Tests.Unit.MessagingModule;

namespace Tests.WireContracts;

/// <summary>
/// The feature-change announcement travels under a name <c>AddHeadlessFeatures</c> declares, so services sharing a
/// broker agree on the topic whatever naming conventions each host configures for its own messages, and an application
/// consumer subscribes to it with no declaration of its own.
/// </summary>
public sealed class FeatureChangedMessageContractTests : TestBase
{
    [Fact]
    public async Task should_publish_and_consume_under_the_declared_name_whatever_the_host_conventions()
    {
        // given - conventions that rename every message the host does not declare
        await using var harness = await MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddHeadlessFeatures(setup => setup.UseEntityFramework<ContractTestDbContext>());
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    setup.UseConventions(static conventions =>
                        conventions
                            .UseKebabCaseMessageNames()
                            .WithMessageNamePrefix("app.")
                            .WithMessageNameSuffix(".event")
                    );
                });
                services.ConfigureMessaging(static messaging => messaging.AddModule<TestAssemblyMessagingModule>());
            },
            AbortToken
        );
        var message = new FeatureChangedMessage
        {
            FeatureNames = ["App.Reports"],
            ProviderName = FeatureValueProviderNames.Tenant,
            ProviderKey = "tenant-1",
            OriginHostName = "node-a",
        };

        // when
        await harness.Publisher.PublishAsync(message, cancellationToken: AbortToken);

        // then
        var published = await harness.WaitForPublishedAsync<FeatureChangedMessage>(cancellationToken: AbortToken);
        var consumed = await harness.WaitForConsumedAsync<FeatureChangedMessage>(cancellationToken: AbortToken);
        published.MessageName.Should().Be("headless.features.changed");
        consumed.MessageName.Should().Be("headless.features.changed");
        harness
            .ServiceProvider.GetRequiredService<IConsumerRegistry>()
            .GetAll()
            .Should()
            .ContainSingle(metadata => metadata.ConsumerType == typeof(AppFeatureChangedConsumer))
            .Which.MessageContractVersion.Should()
            .Be("1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_skip_feature_changed_announcement_on_queue_only_default_for_startup_topology_describe_and_writes(
        bool registerFeaturesAfterMessaging
    )
    {
        // given — Queue-only default transport beside a named Bus transport, in either registration order
        var spyBus = Substitute.For<IBus>();
        var provisioner = new RecordingProvisioner();
        var valueStore = Substitute.For<IFeatureValueStore>();
        var dynamicDefinitions = _CreateEmptyDynamicDefinitionStore();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICurrentPrincipalAccessor>());
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITransportTopologyProvisioner>(provisioner));

        void registerFeatures()
        {
            services.AddHeadlessFeatures(static setup => setup.UseEntityFramework<ContractTestDbContext>());
            services.AddFeatureDefinitionProvider<ContractFeatureDefinitionProvider>();
        }

        if (!registerFeaturesAfterMessaging)
        {
            registerFeatures();
        }

        services.AddSingleton(spyBus);
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.AddTransport("bus").UseInMemory();
        });
        _ConfigureQueueOnlyDefaultTransport(services);

        if (registerFeaturesAfterMessaging)
        {
            registerFeatures();
        }

        services.Replace(ServiceDescriptor.Singleton(valueStore));
        services.Replace(ServiceDescriptor.Singleton(dynamicDefinitions));

        await using var provider = services.BuildServiceProvider();

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        foreach (var resource in await _TopologyResourcesAsync(provider))
        {
            await resource.ProvisionAsync(AbortToken);
        }

        var describedNames = _Describe(provider)
            .GetProperty("messages")
            .EnumerateArray()
            .Select(static x => x.GetProperty("name").GetString())
            .ToArray();

        await provider
            .GetRequiredService<IFeatureManager>()
            .SetAsync(
                "App.Reports",
                "true",
                FeatureValueProviderNames.Tenant,
                "tenant-1",
                forceToSet: true,
                cancellationToken: AbortToken
            );

        var unit = Substitute.For<IUnitOfWork>();
        await provider
            .GetRequiredService<IUnitOfWorkFeatures>()
            .SetAsync(
                unit,
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["App.Reports"] = "false" },
                FeatureValueProviderNames.Tenant,
                providerKey: "tenant-1",
                forceToSet: true,
                cancellationToken: AbortToken
            );

        // then — no Bus/Queue route in topology or describe, no publish, and no post-commit callback
        provisioner.Calls.Should().ContainSingle().Which.Messages.Should().BeEmpty();
        describedNames.Should().NotContain(FeatureChangedMessage.MessageName);
        await spyBus
            .DidNotReceiveWithAnyArgs()
            .PublishAsync(default(FeatureChangedMessage), default, CancellationToken.None);
        unit.DidNotReceiveWithAnyArgs().OnCompleted(default!);
    }

    [Fact]
    public async Task should_still_fail_startup_when_user_explicitly_declares_feature_changed_message_on_queue_only_default()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICurrentPrincipalAccessor>());
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessFeatures(static setup => setup.UseEntityFramework<ContractTestDbContext>());
        services.ConfigureMessaging(static messaging =>
            messaging.Message<FeatureChangedMessage>(FeatureChangedMessage.MessageName, MessageLanes.Bus, "1")
        );
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        _ConfigureQueueOnlyDefaultTransport(services);

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*QueueOnly*");
    }

    [Fact]
    public async Task should_still_fail_startup_when_bus_consumer_subscribes_to_feature_changed_on_queue_only_default()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICurrentPrincipalAccessor>());
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessFeatures(static setup => setup.UseEntityFramework<ContractTestDbContext>());
        services.ConfigureMessaging(static messaging => messaging.AddModule<TestAssemblyMessagingModule>());
        services.AddHeadlessMessaging(static setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        _ConfigureQueueOnlyDefaultTransport(services);

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*QueueOnly*");
    }

    [Fact]
    public async Task should_publish_feature_changed_via_manual_ibus_when_headless_messaging_is_not_registered()
    {
        // given — manual IBus in DI without AddHeadlessMessaging
        var spyBus = Substitute.For<IBus>();
        var valueStore = Substitute.For<IFeatureValueStore>();
        var dynamicDefinitions = _CreateEmptyDynamicDefinitionStore();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICurrentPrincipalAccessor>());
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessFeatures(static setup => setup.UseEntityFramework<ContractTestDbContext>());
        services.AddFeatureDefinitionProvider<ContractFeatureDefinitionProvider>();
        services.AddSingleton(spyBus);
        services.Replace(ServiceDescriptor.Singleton(valueStore));
        services.Replace(ServiceDescriptor.Singleton(dynamicDefinitions));

        await using var provider = services.BuildServiceProvider();

        // when
        await provider
            .GetRequiredService<IFeatureManager>()
            .SetAsync(
                "App.Reports",
                "true",
                FeatureValueProviderNames.Tenant,
                "tenant-1",
                forceToSet: true,
                cancellationToken: AbortToken
            );

        // then
        await spyBus
            .Received(1)
            .PublishAsync(
                Arg.Is<FeatureChangedMessage>(static m => m.FeatureNames.SequenceEqual(new[] { "App.Reports" })),
                Arg.Any<PublishOptions>(),
                CancellationToken.None
            );
    }

    private static void _ConfigureQueueOnlyDefaultTransport(IServiceCollection services)
    {
        foreach (
            var descriptor in services
                .Where(static d =>
                    !d.IsKeyedService
                    && (
                        d.ServiceType == typeof(IBusTransport)
                        || (
                            d.ServiceType == typeof(MessagingProviderCapabilities)
                            && d.ImplementationInstance
                                is MessagingProviderCapabilities { Role: MessagingProviderRole.Transport }
                        )
                    )
                )
                .ToList()
        )
        {
            services.Remove(descriptor);
        }

        services.AddMessagingProviderCapabilities(
            MessagingProviderCapabilities.Transport(
                "QueueOnly",
                [MessageLane.Queue],
                supportsIndependentLaneTopology: false
            )
        );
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

    private static IDynamicFeatureDefinitionStore _CreateEmptyDynamicDefinitionStore()
    {
        var store = Substitute.For<IDynamicFeatureDefinitionStore>();
        store
            .GetFeaturesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<FeatureDefinition>>([]));
        store
            .GetGroupsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<FeatureGroupDefinition>>([]));
        store
            .GetOrDefaultAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<FeatureDefinition?>(null));
        return store;
    }

    private sealed class ContractFeatureDefinitionProvider : IFeatureDefinitionProvider
    {
        public void Define(IFeatureDefinitionContext context) =>
            context.AddGroup("App").AddChild(new() { Name = "App.Reports", DefaultValue = "false" });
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

    private sealed class ContractTestDbContext(DbContextOptions<ContractTestDbContext> options) : DbContext(options);
}

/// <summary>An application's consumer of the announcement, declared the way any host declares one.</summary>
[BusConsumer("tests.features.changed-watcher", EveryInstance = true)]
public sealed class AppFeatureChangedConsumer : IConsume<FeatureChangedMessage>
{
    public ValueTask ConsumeAsync(ConsumeContext<FeatureChangedMessage> context, CancellationToken cancellationToken) =>
        ValueTask.CompletedTask;
}
