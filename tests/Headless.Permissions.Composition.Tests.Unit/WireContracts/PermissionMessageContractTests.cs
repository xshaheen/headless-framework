// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Text.Json;
using Headless;
using Headless.Caching;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Messaging.Transport;
using Headless.Permissions;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TestAssemblyMessagingModule = Headless.Permissions.Composition.Tests.Unit.MessagingModule;

namespace Tests.WireContracts;

/// <summary>
/// The permission announcements travel under names <c>AddHeadlessPermissions</c> declares, so services sharing a
/// broker agree on the topics whatever naming conventions each host configures for its own messages, and an
/// application consumer subscribes to them with no declaration of its own.
/// </summary>
public sealed class PermissionMessageContractTests : TestBase
{
    [Fact]
    public async Task should_publish_and_consume_the_grant_change_under_the_declared_name()
    {
        // given
        await using var harness = await _CreateHarnessAsync();
        var message = new PermissionGrantChangedMessage
        {
            PermissionNames = ["Orders.Create"],
            ProviderName = PermissionGrantProviderNames.Role,
            ProviderKey = "admin",
            OriginHostName = "node-a",
        };

        // when
        await harness.Publisher.PublishAsync(message, cancellationToken: AbortToken);

        // then
        var published = await harness.WaitForPublishedAsync<PermissionGrantChangedMessage>(
            cancellationToken: AbortToken
        );
        var consumed = await harness.WaitForConsumedAsync<PermissionGrantChangedMessage>(cancellationToken: AbortToken);
        published.MessageName.Should().Be("headless.permissions.grant-changed");
        consumed.MessageName.Should().Be("headless.permissions.grant-changed");
        _ContractVersionOf<AppPermissionGrantChangedConsumer>(harness).Should().Be("1");
    }

    [Fact]
    public async Task should_publish_and_consume_the_definitions_change_under_the_declared_name()
    {
        // given
        await using var harness = await _CreateHarnessAsync();
        var message = new DynamicPermissionDefinitionsChanged
        {
            UniqueId = "change-1",
            Permissions = ["Orders.Create"],
        };

        // when
        await harness.Publisher.PublishAsync(message, cancellationToken: AbortToken);

        // then
        var published = await harness.WaitForPublishedAsync<DynamicPermissionDefinitionsChanged>(
            cancellationToken: AbortToken
        );
        var consumed = await harness.WaitForConsumedAsync<DynamicPermissionDefinitionsChanged>(
            cancellationToken: AbortToken
        );
        published.MessageName.Should().Be("headless.permissions.definitions-changed");
        consumed.MessageName.Should().Be("headless.permissions.definitions-changed");
        _ContractVersionOf<AppPermissionDefinitionsChangedConsumer>(harness).Should().Be("1");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_skip_permission_announcements_on_queue_only_default_for_startup_topology_describe_grants_and_dynamic_definitions(
        bool registerPermissionsAfterMessaging
    )
    {
        // given — Queue-only default transport beside a named Bus transport, in either registration order
        var spyBus = Substitute.For<IBus>();
        var provisioner = new RecordingProvisioner();
        var grantStore = Substitute.For<IPermissionGrantStore>();
        var definitionRepository = _CreateEmptyDefinitionRepository();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessGuidGenerator();
        services.AddSingleton<IDistributedLock>(_CreateAcquiringLock());
        services.AddSingleton(TimeProvider.System);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ITransportTopologyProvisioner>(provisioner));

        void registerPermissions()
        {
            services.AddHeadlessPermissions(static setup => setup.UseEntityFramework<ContractTestDbContext>());
            services.AddPermissionDefinitionProvider<ContractPermissionDefinitionProvider>();
        }

        if (!registerPermissionsAfterMessaging)
        {
            registerPermissions();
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

        if (registerPermissionsAfterMessaging)
        {
            registerPermissions();
        }

        services.Replace(ServiceDescriptor.Singleton(grantStore));
        services.Replace(ServiceDescriptor.Singleton(definitionRepository));

        await using var provider = services.BuildServiceProvider();

        // when — startup, topology, describe, autonomous grant write, enlisted grant write, and dynamic definitions save all run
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
            .GetRequiredService<IPermissionManager>()
            .SetAndCommitAsync(
                Permission.FromRuntimeName("Orders.Create"),
                PermissionGrantProviderNames.Role,
                "admin",
                isGranted: true,
                AbortToken
            );

        var unit = Substitute.For<IUnitOfWork>();
        await provider
            .GetRequiredService<IUnitOfWorkPermissions>()
            .SetAsync(
                unit,
                Permission.FromRuntimeName("Orders.Create"),
                PermissionGrantProviderNames.Role,
                "admin",
                isGranted: true,
                AbortToken
            );

        await provider.GetRequiredService<IDynamicPermissionDefinitionStore>().SaveAsync(AbortToken);

        // then — neither Bus nor Queue route exists in topology or describe, no sends run, no post-commit callback is added
        provisioner.Calls.Should().ContainSingle().Which.Messages.Should().BeEmpty();
        describedNames.Should().NotContain(PermissionGrantChangedMessage.MessageName);
        describedNames.Should().NotContain(DynamicPermissionDefinitionsChanged.MessageName);
        await spyBus
            .DidNotReceiveWithAnyArgs()
            .PublishAsync(default(PermissionGrantChangedMessage), default, CancellationToken.None);
        await spyBus
            .DidNotReceiveWithAnyArgs()
            .PublishAsync(default(DynamicPermissionDefinitionsChanged), default, AbortToken);
        unit.DidNotReceiveWithAnyArgs().OnCompleted(default!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_still_fail_startup_when_user_explicitly_declares_either_permission_announcement_on_queue_only_default(
        bool declareDynamicDefinitions
    )
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessPermissions(static setup => setup.UseEntityFramework<ContractTestDbContext>());
        services.ConfigureMessaging(messaging =>
        {
            if (declareDynamicDefinitions)
            {
                messaging.Message<DynamicPermissionDefinitionsChanged>(
                    DynamicPermissionDefinitionsChanged.MessageName,
                    MessageLanes.Bus,
                    "1"
                );
            }
            else
            {
                messaging.Message<PermissionGrantChangedMessage>(
                    PermissionGrantChangedMessage.MessageName,
                    MessageLanes.Bus,
                    "1"
                );
            }
        });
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
    public async Task should_still_fail_startup_when_bus_consumer_subscribes_to_permission_announcements_on_queue_only_default()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessPermissions(static setup => setup.UseEntityFramework<ContractTestDbContext>());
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
    public async Task should_publish_permission_announcements_via_manual_ibus_when_headless_messaging_is_not_registered()
    {
        // given — manual IBus in DI without AddHeadlessMessaging
        var spyBus = Substitute.For<IBus>();
        var grantStore = Substitute.For<IPermissionGrantStore>();
        var definitionRepository = _CreateEmptyDefinitionRepository();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddHeadlessGuidGenerator();
        services.AddSingleton<IDistributedLock>(_CreateAcquiringLock());
        services.AddSingleton(TimeProvider.System);
        services.AddHeadlessPermissions(static setup => setup.UseEntityFramework<ContractTestDbContext>());
        services.AddPermissionDefinitionProvider<ContractPermissionDefinitionProvider>();
        services.AddSingleton(spyBus);
        services.Replace(ServiceDescriptor.Singleton(grantStore));
        services.Replace(ServiceDescriptor.Singleton(definitionRepository));

        await using var provider = services.BuildServiceProvider();

        // when
        await provider
            .GetRequiredService<IPermissionManager>()
            .SetAndCommitAsync(
                Permission.FromRuntimeName("Orders.Create"),
                PermissionGrantProviderNames.Role,
                "admin",
                isGranted: true,
                AbortToken
            );
        await provider.GetRequiredService<IDynamicPermissionDefinitionStore>().SaveAsync(AbortToken);

        // then
        await spyBus
            .Received(1)
            .PublishAsync(
                Arg.Is<PermissionGrantChangedMessage>(static m =>
                    m.PermissionNames.SequenceEqual(new[] { "Orders.Create" })
                ),
                Arg.Any<PublishOptions>(),
                CancellationToken.None
            );
        await spyBus
            .Received(1)
            .PublishAsync(
                Arg.Is<DynamicPermissionDefinitionsChanged>(static m => m.Permissions.Contains("Orders.Create")),
                Arg.Any<PublishOptions>(),
                AbortToken
            );
    }

    private static IPermissionDefinitionRecordRepository _CreateEmptyDefinitionRepository()
    {
        var repository = Substitute.For<IPermissionDefinitionRecordRepository>();
        repository.GetGroupsListAsync(Arg.Any<CancellationToken>()).Returns([]);
        repository.GetPermissionsListAsync(Arg.Any<CancellationToken>()).Returns([]);
        return repository;
    }

    private static IDistributedLock _CreateAcquiringLock()
    {
        var lockProvider = Substitute.For<IDistributedLock>();
        var lease = Substitute.For<IDistributedLease>();
        lockProvider
            .TryAcquireAsync(Arg.Any<string>(), Arg.Any<DistributedLockAcquireOptions?>(), Arg.Any<CancellationToken>())
            .Returns(lease);
        return lockProvider;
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

    private sealed class ContractPermissionDefinitionProvider : IPermissionDefinitionProvider
    {
        public void Define(IPermissionDefinitionContext context) =>
            context.AddGroup("Orders").AddChild(Permission.FromRuntimeName("Orders.Create"));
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

    // Conventions that rename every message the host does not declare.
    private static Task<MessagingTestHarness> _CreateHarnessAsync()
    {
        return MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddHeadlessPermissions(setup => setup.UseEntityFramework<ContractTestDbContext>());
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    setup.UseConventions(static conventions =>
                        conventions.UseKebabCaseMessageNames().WithMessageNameSuffix(".event")
                    );
                });
                services.ConfigureMessaging(static messaging => messaging.AddModule<TestAssemblyMessagingModule>());
            },
            AbortToken
        );
    }

    private static string _ContractVersionOf<TConsumer>(MessagingTestHarness harness)
    {
        return harness
            .ServiceProvider.GetRequiredService<IConsumerRegistry>()
            .GetAll()
            .Single(metadata => metadata.ConsumerType == typeof(TConsumer))
            .MessageContractVersion;
    }

    private sealed class ContractTestDbContext(DbContextOptions<ContractTestDbContext> options) : DbContext(options);
}

/// <summary>An application's consumer of the grant announcement, declared the way any host declares one.</summary>
[BusConsumer("tests.permissions.grant-changed-watcher", EveryInstance = true)]
public sealed class AppPermissionGrantChangedConsumer : IConsume<PermissionGrantChangedMessage>
{
    public ValueTask ConsumeAsync(
        ConsumeContext<PermissionGrantChangedMessage> context,
        CancellationToken cancellationToken
    ) => ValueTask.CompletedTask;
}

/// <summary>An application's consumer of the definitions announcement, declared as any host declares one.</summary>
[BusConsumer("tests.permissions.definitions-changed-watcher", EveryInstance = true)]
public sealed class AppPermissionDefinitionsChangedConsumer : IConsume<DynamicPermissionDefinitionsChanged>
{
    public ValueTask ConsumeAsync(
        ConsumeContext<DynamicPermissionDefinitionsChanged> context,
        CancellationToken cancellationToken
    ) => ValueTask.CompletedTask;
}
