// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using Headless.Checks;
using Headless.Coordination;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Messaging.Coordination;
using Headless.Messaging.Internal;
using Headless.Messaging.Processor;
using Headless.Messaging.RequestReply;
using Headless.Messaging.Transactions;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Reliability;
using Headless.Serializer;
using Headless.UnitOfWork;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging;

/// <summary>
/// Provides extension methods for registering and configuring messaging services
/// in a <see cref="IServiceCollection"/> dependency injection container.
/// </summary>
public static class SetupMessaging
{
    /// <summary>
    /// Registers and configures all messaging services, consumers, and transport infrastructure.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">A delegate to configure messaging options, storage, transport, and message consumers.</param>
    /// <returns>A <see cref="MessagingBuilder"/> for additional messaging configuration.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="configure"/> is null.</exception>
    /// <remarks>
    /// <para>
    /// This method configures messaging infrastructure. Consumers declare themselves with
    /// <see cref="BusConsumerAttribute"/> or <see cref="QueueConsumerAttribute"/> and register through their
    /// project's <c>IModule</c> class, added with <c>services.AddModule&lt;Orders.OrdersModule&gt;()</c>.
    /// </para>
    /// <para>
    /// <strong>Example:</strong>
    /// <code>
    /// services.AddModule&lt;Orders.OrdersModule&gt;();
    /// services.AddHeadlessMessaging(setup =>
    /// {
    ///     // Configure infrastructure
    ///     setup.Options.RetryPolicy.MaxPersistedRetries = 15;
    ///     setup.Options.SucceededMessageRetention = TimeSpan.FromDays(1);
    ///     setup.UseSqlServer("connection_string");
    ///     setup.UseRabbitMq(rabbit =>
    ///     {
    ///         rabbit.HostName = "localhost";
    ///         rabbit.Port = 5672;
    ///     });
    ///
    ///     setup.Tune(OrderPlacedHandler.Identity, consumer => consumer.Concurrency(5));
    /// });
    /// </code>
    /// </para>
    /// </remarks>
    public static MessagingBuilder AddHeadlessMessaging(
        this IServiceCollection services,
        Action<MessagingSetupBuilder> configure
    )
    {
        Argument.IsNotNull(configure);

        var options = new MessagingOptions();
        var setup = new MessagingSetupBuilder(services, options);

        configure(setup);

        return _RegisterCoreMessagingServices(services, setup);
    }

    private static MessagingBuilder _RegisterCoreMessagingServices(
        IServiceCollection services,
        MessagingSetupBuilder setup
    )
    {
        var options = setup.Options;

        if (setup.OutboxBuilders.Find(static builder => !builder.IsConfigured) is { } unconfigured)
        {
            throw new InvalidOperationException(
                $"AddOutbox(\"{unconfigured.Name}\") was called without a storage. Chain UsePostgreSqlEntityFramework<TContext>(), UseSqlServerEntityFramework<TContext>(), UsePostgreSql(...), or UseSqlServer(...) on it."
            );
        }

        if (setup.TransportBuilders.Find(static builder => !builder.IsConfigured) is { } unconfiguredTransport)
        {
            throw new InvalidOperationException(
                $"AddTransport(\"{unconfiguredTransport.Name}\") was called without a provider. Chain the transport's "
                    + "Use… call on it, such as AddTransport(name).UseRabbitMq(...)."
            );
        }

        services.TryAddSingleton(new MessagingMarkerService("Messaging"));
        MessagingBuilder.GetOrAddMiddlewareDescriptorRegistry(services);
        services.AddHeadlessGuidGenerator();
        services.TryAddSingleton(TimeProvider.System);
        // Failure waits ride out an unresponsive store or broker, so they keep real time even under a faked app clock;
        // keyed apart from it so a test can step through them without faking every schedule.
        services.TryAddKeyedSingleton(MessagingOptions.BackoffClockServiceKey, TimeProvider.System);
        // Idempotent: registers the singleton IUnitOfWorkFactory exactly once regardless of registration order
        // with other consumer packages (Headless.EntityFramework, Headless.Jobs).
        services.AddUnitOfWork();
        // Tenant context primitives shared across packages — the AsyncLocal accessor + AddOrReplaceFallbackSingleton
        // wire CurrentTenant (AsyncLocal-backed) as the framework default while letting Headless.Api / EF / consumer
        // overrides supply a real implementation. NullCurrentTenant remains the fallback that's stripped when a real
        // registration appears. CurrentTenant.Id returns null when nothing populates the AsyncLocal, so the publish
        // strict-tenancy guard (#238) still fails fast when TenantContextRequired = true and no caller / seam set a tenant.
        services.TryAddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
        services.AddOrReplaceFallbackSingleton<ICurrentTenant, NullCurrentTenant, CurrentTenant>();
        // The registry folds every declaration recorded in the collection the first time anything resolves it, so a
        // contribution counts whether it came before or after this call, and a publish before startup already sees the
        // declared names.
        services.TryAddSingleton(static sp => BuildConsumerRegistry(sp));
        services.TryAddSingleton<IConsumerRegistry>(sp => sp.GetRequiredService<ConsumerRegistry>());
        services.TryAddSingleton<IMessageMetadataRegistry>(sp =>
        {
            var registry = sp.GetRequiredService<ConsumerRegistry>();
            return new MessageMetadataRegistry(
                registry.DeclaredRoutes,
                registry,
                sp.GetRequiredService<IOptions<MessagingOptions>>()
            );
        });
        services.TryAddSingleton(static sp => new TransportEnvelopeGate(
            sp.GetRequiredService<IMessageMetadataRegistry>()
        ));
        services.TryAddSingleton<IConsumeContextAccessor, AsyncLocalConsumeContextAccessor>();
        services.TryAddSingleton<IMessagePublishRequestFactory, MessagePublishRequestFactory>();
        services.TryAddSingleton(sp =>
            MessagingCapabilityModel.Compose(sp.GetServices<MessagingProviderCapabilities>())
        );
        services.TryAddSingleton<IMessagingCapabilityModel>(sp => sp.GetRequiredService<MessagingCapabilityModel>());
        services.TryAddSingleton<IMessageCapabilityGate>(sp => sp.GetRequiredService<MessagingCapabilityModel>());

        // Native OpenTelemetry emitter: the enricher snapshot (built-ins gated by the Suppress* toggles plus any
        // custom enrichers) is captured once here from the setup-time instrumentation config. Instruments and the
        // ActivitySource are near-free until an exporter subscribes to the Headless.Messaging scope.
        var messagingEnrichers = setup.Instrumentation.BuildEnrichers();
        var includeTenantIdInMetricTags = setup.Instrumentation.IncludeTenantIdInMetricTags;
        services.TryAddSingleton(sp => new InboxMetricPolicy(
            includeTenantIdInMetricTags
                ? (
                    sp.GetService<IOptions<TenantTelemetryOptions>>()?.Value ?? new TenantTelemetryOptions()
                ).AttributeName
                : null
        ));
        services.TryAddSingleton(sp => MessagingMetrics.Create(sp.GetService<IMeterFactory>()));
        services.TryAddSingleton(sp => new MessagingTelemetry(
            messagingEnrichers,
            sp.GetService<ILogger<MessagingTelemetry>>(),
            sp.GetService<IOptions<TenantTelemetryOptions>>()?.Value,
            sp.GetService<ILogTextMasker>(),
            sp.GetRequiredService<MessagingMetrics>()
        ));

        // Resolving it validates the primary storage and every AddOutbox(name) registration together, so the
        // bootstrapper resolves it before storage initialization and a misconfiguration fails host startup.
        services.TryAddSingleton(MessagingOutboxes.Create);
        services.TryAddSingleton<OutboxMessageWriter>();
        services.TryAddSingleton<IMessageRevoker, MessageRevoker>();
        services.TryAddSingleton<IRuntimeConsumerRegistry, RuntimeConsumerRegistry>();
        services.TryAddSingleton<IRuntimeSubscriber, RuntimeSubscriber>();
        services.TryAddSingleton<IConsumerHostOwnership, ConsumerHostOwnership>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostManifestSection, MessagingHostManifestSection>());

        services.TryAddSingleton<IConsumerServiceSelector, ConsumerServiceSelector>();
        services.TryAddSingleton<IConsumeMiddlewarePipeline, ConsumeMiddlewarePipeline>();
        services.TryAddSingleton<IConsumeBatchMiddlewarePipeline, ConsumeBatchMiddlewarePipeline>();
        // Singleton-with-internal-AsyncScope, mirroring IConsumeMiddlewarePipeline above. Both publishers
        // it serves are Singleton too, so a Scoped pipeline would be a captive dependency. Per-publish
        // scope is created inside ExecuteAsync so scoped publish middleware instances resolve fresh per call.
        services.TryAddSingleton<IPublishMiddlewarePipeline, PublishMiddlewarePipeline>();
        services.TryAddSingleton<ISubscribeInvoker, SubscribeInvoker>();
        services.TryAddSingleton<MethodMatcherCache>();

        // Each transport's ITransportTopologyProvisioner becomes one provisioned resource, so the deployment's
        // resources provision creates the broker topology the registered consumers and messages need, and the running
        // host checks it once after it starts, behind readiness, instead of each consumer client checking its own objects.
        services.AddResourceProvisionerSource<TransportTopologyProvisionerSource>();

        services.TryAddSingleton<IConsumerRegister, ConsumerRegister>();

        // One per host: consumer clients and the outbox sender both report into it, so a publish-only host still
        // learns that its broker went away.
        services.TryAddSingleton<TransportConnectivity>();

        // Fallback lock provider under the messaging-scoped key. Isolated from any app-level
        // IDistributedLock so UseStorageLock always targets the provider wired via
        // MessagingBuilder.UseDistributedLock(…), not an unrelated app registration.
        services.TryAddKeyedSingleton<IDistributedLock, NullDistributedLock>(MessagingKeys.LockProvider);
        services.TryAddSingleton<INodeMembership, NullNodeMembership>();

        // Every host cleans every store until AddHeadlessCoordination replaces this with the cluster-wide election.
        services.TryAddSingleton<IClusterDutyElection, LocalClusterDutyElection>();

        //Processors
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IProcessingServer, IDispatcher>(sp => sp.GetRequiredService<IDispatcher>())
        );
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IProcessingServer, IConsumerRegister>(sp =>
                sp.GetRequiredService<IConsumerRegister>()
            )
        );
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IProcessingServer, MessageProcessingServer>());

        //Queue's message processor
        services.TryAddSingleton<MessageNeedToRetryProcessor>();
        services.TryAddSingleton<IRetryProcessorMonitor>(sp => sp.GetRequiredService<MessageNeedToRetryProcessor>());

        // Dead-owner recovery bridge: always-on, decoupled from UseStorageLock. When no real
        // INodeMembership is wired the registered NullNodeMembership makes the bridge a benign no-op
        // (empty snapshot, no NodeLeft events). Cross-node safety rests on the owner-scoped conditional
        // reclaim UPDATE being idempotent, not on a held lock.
        services.AddDeadOwnerReclaimer<MessagingDeadOwnerReclaimer>();

        services.TryAddSingleton<TransportCheckProcessor>();
        services.TryAddSingleton<MessageDelayedProcessor>();
        services.TryAddSingleton<CollectorProcessor>();
        services.TryAddSingleton<OutboxInitializationProcessor>();
        services.TryAddSingleton<BacklogSamplingProcessor>();

        //Sender
        services.TryAddSingleton<MessageStateObservers>();
        services.TryAddSingleton<IMessageSender, MessageSender>();

        // Every consuming host can be reached by a request, so every one can answer it, even with a fault only.
        services.TryAddSingleton<ResponderReplies>();

        services.TryAddSingleton<IMessageSerializer, JsonUtf8Serializer>();

        // One id per host: every-instance subscriptions name their per-process broker object after it.
        services.TryAddSingleton<MessagingInstanceId>();

        // Warning: IPublishMessageSender need to inject at extension project.
        services.TryAddSingleton<ISubscribeExecutor, SubscribeExecutor>();
        services.TryAddSingleton<IConsumeBatchExecutor, BatchSubscribeExecutor>();

        // One limiter per rate-limited consumer identity, shared by its deliveries and disposed with the host.
        services.TryAddSingleton<ConsumerRateLimiters>();

        services.TryAddSingleton<IDispatcher, Dispatcher>();

        // The sequential intake locks this host holds, so the dashboard can name the host that holds one.
        services.TryAddSingleton<SequentialIntakeHolds>();

        // Circuit breaker
        services.AddMetrics();
        services.TryAddSingleton(sp => sp.GetRequiredService<ConsumerRegistry>().CircuitBreakers);
        services.TryAddSingleton<CircuitBreakerMetrics>();
        services.TryAddSingleton<CircuitStateObservers>();
        services.TryAddSingleton<ICircuitBreakerStateManager, CircuitBreakerStateManager>();
        services.TryAddSingleton<ICircuitBreakerMonitor>(sp => sp.GetRequiredService<ICircuitBreakerStateManager>());

        // Recorded per extension so a test host can later take one provider's registrations out exactly, such as
        // replacing a broker transport with the in-memory one, instead of guessing which descriptors were its own.
        var extensionRegistrations = MessagingExtensionRegistrations.GetOrAdd(services);

        foreach (var serviceExtension in setup.Extensions)
        {
            extensionRegistrations.Record(services, serviceExtension);
        }

        // The default transport and every named one; each resolves its broker services only when first used.
        services.TryAddSingleton(MessagingTransports.Create);

        // Generic publisher facades are provider-order independent. They resolve transport/storage implementations
        // only after the immutable capability gate accepts the individual call.
        services.TryAddSingleton(sp =>
        {
            ITransport ResolveTransport(MessageLane lane) =>
                lane switch
                {
                    MessageLane.Bus => sp.GetRequiredService<IBusTransport>(),
                    MessageLane.Queue => sp.GetRequiredService<IQueueTransport>(),
                    _ => throw new ArgumentOutOfRangeException(
                        nameof(lane),
                        lane,
                        "A defined messaging lane is required."
                    ),
                };

            // A named target is built once per transport, on its first publish.
            var namedTargets = new ConcurrentDictionary<string, PublishTarget>(StringComparer.OrdinalIgnoreCase);
            PublishTarget? ResolveNamedTarget(string name) =>
                sp.GetRequiredService<MessagingTransports>().TryGet(name, out var transport)
                    ? namedTargets.GetOrAdd(transport.Name!, static (_, t) => PublishTarget.For(t), transport)
                    : null;

            var messagingOptions = sp.GetRequiredService<IOptions<MessagingOptions>>().Value;

            return new MessagePublisher(
                sp.GetRequiredService<IMessageSerializer>(),
                ResolveTransport,
                sp.GetRequiredService<IMessagePublishRequestFactory>(),
                sp.GetRequiredService<IPublishMiddlewarePipeline>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<IMessageCapabilityGate>(),
                () => sp.GetService<MessagingOutboxes>(),
                () => sp.GetService<OutboxMessageWriter>(),
                sp.GetService<MessagingTelemetry>(),
                messagingOptions.TransportPublishTimeout,
                messagingOptions.DefaultDeliveryMode,
                sp.GetRequiredService<ConsumerRegistry>().DeclaredRoutes,
                sp.GetService<ILogger<MessagePublisher>>(),
                ResolveNamedTarget,
                BackoffClock.Resolve(sp),
                sp.GetService<IMessageClaimCheck>()
            );
        });
        // Singleton: these facades are autonomous, so they hold no scope-bound state and framework singletons
        // (HybridCache, the distributed lock primitives) can depend on them. Enlisting a publish in a caller's
        // active unit of work is the unit-of-work outbox's job, reached from the unit itself.
        services.TryAddSingleton<IBus>(sp => new Bus(sp.GetRequiredService<MessagePublisher>()));
        services.TryAddSingleton<IQueue>(sp => new Queue(sp.GetRequiredService<MessagePublisher>()));
        services.TryAddSingleton<ICommittedQueue>(sp => new CommittedQueue(sp.GetRequiredService<MessagePublisher>()));
        // Optional framework announcements check this gate before resolving IBus so a Queue-only default transport
        // skips sends without opening broker connections or pulling a named Bus transport into default announcements.
        services.TryAddSingleton<IOptionalBusAnnouncementGate>(static sp => new OptionalBusAnnouncementGate(sp));

        // A named transport's IBus and IQueue are keyed by its name, so [FromKeyedServices("partner")] picks the broker;
        // the unkeyed ones above stay the default transport's.
        foreach (var transport in setup.TransportBuilders)
        {
            var name = transport.Name;
            services.AddKeyedSingleton<IBus>(name, (sp, _) =>
                new Bus(
                    sp.GetRequiredService<MessagePublisher>(),
                    PublishTarget.For(sp.GetRequiredService<MessagingTransports>().Get(name))
                )
            );
            services.AddKeyedSingleton<IQueue>(name, (sp, _) =>
                new Queue(
                    sp.GetRequiredService<MessagePublisher>(),
                    PublishTarget.For(sp.GetRequiredService<MessagingTransports>().Get(name))
                )
            );
        }

        // The other half of that split: unit.Outbox resolves this feature from the unit's scope, so a publish
        // reached from a unit of work always enlists in it and refuses when the storage cannot join. A singleton
        // like the publisher it wraps; the unit it enlists in arrives as an argument on every call.
        services.TryAddSingleton<IUnitOfWorkOutbox>(sp => new UnitOfWorkOutboxFeature(
            sp.GetRequiredService<MessagePublisher>()
        ));

        // Register options with values that were set during AddHeadlessMessaging configuration.
        // Don't re-register setupAction as it contains consumer registration logic that
        // requires Services/Registry to be initialized - which only happens in AddHeadlessMessaging.
        services.Configure<MessagingOptions, MessagingOptionsValidator>(options.CopyTo);
        // After the copy, which carries any enum converter the application chose for its messages; that one stays.
        services
            .AddOptions<MessagingOptions>()
            .Configure<IServiceProvider>(
                static (messaging, sp) => sp.GetService<EnumNaming>()?.ApplyToStorage(messaging.JsonSerializerOptions)
            );

        // Register and validate circuit breaker and retry processor options via DI pipeline
        services.Configure<CircuitBreakerOptions, CircuitBreakerOptionsValidator>(cb =>
            options.CircuitBreaker.CopyTo(cb)
        );
        services.Configure<RetryProcessorOptions, RetryProcessorOptionsValidator>(rp =>
            options.RetryProcessor.CopyTo(rp)
        );

        var consumeOnly = setup.FreezeConsumeOnly();
        if (consumeOnly.Length != 0)
        {
            services.AddSingleton(new MessagingConsumeOnlyContribution(consumeOnly));
        }

        //Startup and Hosted
        services.TryAddSingleton<Bootstrapper>();
        services.TryAddSingleton<IBootstrapper>(sp => sp.GetRequiredService<Bootstrapper>());
        services.AddHostedService(sp => sp.GetRequiredService<Bootstrapper>());

        // Readiness for every host, consuming or publish-only; the probes read state only and connect to nothing.
        MessagingHealthChecks.Add(
            services,
            hasAdditionalOutboxes: setup.OutboxBuilders.Count != 0,
            [.. setup.TransportBuilders.Select(static transport => transport.Name)]
        );

        return new MessagingBuilder(services);
    }

    /// <summary>
    /// Builds and freezes the host's consumer registry from everything recorded in the service collection: the message
    /// declarations, in registration order, then every added generated module, the <c>Tune</c> calls, and the
    /// <c>ConsumeOnly</c> entries. The container calls it once per provider, the first time anything resolves the
    /// registry, so a <see cref="MessagingContributionExtensions.ConfigureMessaging"/> contribution counts whether it ran
    /// before or after <see cref="AddHeadlessMessaging"/>.
    /// </summary>
    internal static ConsumerRegistry BuildConsumerRegistry(IServiceProvider provider) =>
        BuildConsumerRegistry(provider, new ConsumerRegistry());

    /// <summary>
    /// Folds the host's registrations into <paramref name="registry"/> and freezes it.
    /// </summary>
    internal static ConsumerRegistry BuildConsumerRegistry(IServiceProvider provider, ConsumerRegistry registry)
    {
        var options = provider.GetRequiredService<IOptions<MessagingOptions>>().Value;
        var declarations = MessageDeclarationFold.Create(provider.GetServices<MessageDeclaration>());
        var lanePolicy = MessageLanePolicy.Create(declarations, options);
        registry.SetLanePolicy(lanePolicy);

        var catalog = CreateModuleCatalog(provider.GetServices<MessagingModuleContribution>());
        foreach (var topic in catalog.Topics)
        {
            registry.RegisterTopic(topic);
        }

        foreach (var contract in declarations.Contracts)
        {
            registry.RegisterTopic(
                new MessageTopicDeclaration(
                    contract.MessageType,
                    contract.Name,
                    contract.Capture,
                    "a ConfigureMessaging contract"
                )
            );
        }

        // Generated modules register after the contracts, so their consumers read the contract versions those contracts
        // declare.
        var registrations = new List<MessageRegistration>(declarations.Routes);
        registrations.AddRange(CreateModuleRegistrations(catalog, declarations.Routes));

        var controls = new MessagingHostControls(
            [.. provider.GetServices<MessagingTuningContribution>().Select(static x => x.Tuning)],
            [.. provider.GetServices<MessagingConsumeOnlyContribution>().SelectMany(static x => x.Entries)],
            provider.GetService<IConfiguration>(),
            options.DefaultFailurePolicy
        );

        var transportNames = provider
            .GetServices<MessagingTransportRegistration>()
            .Select(static registration => registration.Name)
            .ToArray();
        // Read from the descriptors recorded while configuring services, so the check needs no middleware instance.
        var middleware = provider.GetService<IMiddlewareDescriptorRegistry>()?.Descriptors ?? [];
        var maxOpenDuration = provider.GetRequiredService<IOptions<CircuitBreakerOptions>>().Value.MaxOpenDuration;
        var consumeFilter = _RegisterConsumers(
            registrations,
            options,
            registry,
            controls,
            transportNames,
            middleware,
            lanePolicy,
            maxOpenDuration
        );
        // Keep the name, version and lane policy for consumers and keyed sends, but don't advertise a default
        // announcement route to providers with no Bus. Their capability factories may themselves read this registry.
        if (!_HasDefaultBusTransport(provider) && declarations.Routes.Any(static r => r.IsOptional))
        {
            declarations = declarations with
            {
                Routes = [.. declarations.Routes.Where(static r => !r.IsOptional || r.Lane != MessageLane.Bus)],
            };
        }

        registry.Complete(declarations, consumeFilter, lanePolicy);

        return registry;
    }

    /// <summary>Runs every added generated module once, however many times it was added.</summary>
    internal static MessagingCatalogBuilder CreateModuleCatalog(IEnumerable<MessagingModuleContribution> modules)
    {
        var catalog = new MessagingCatalogBuilder();
        var added = new HashSet<Type>();
        foreach (var module in modules)
        {
            if (added.Add(module.ModuleType))
            {
                catalog.AddModule(module.ModuleType, module.Register);
            }
        }

        return catalog;
    }

    /// <summary>
    /// Turns each consumer the host's modules declare into a consumer-only registration of its message on its lane.
    /// </summary>
    /// <remarks>
    /// A generated consumer carries no message-level settings, so it takes its message's contract version from the
    /// registration that declares the message on that lane, such as a <c>Message(topic, lanes, version)</c> contract, and
    /// the initial version when nothing declares it.
    /// </remarks>
    internal static IEnumerable<MessageRegistration> CreateModuleRegistrations(
        MessagingCatalogBuilder catalog,
        IReadOnlyCollection<MessageRegistration> declared
    )
    {
        if (catalog.Consumers.Count == 0)
        {
            return [];
        }

        var contractVersions = new Dictionary<(Type MessageType, MessageLane Lane), string>();
        foreach (var registration in declared.Where(static registration => registration.DeclaresMessage))
        {
            contractVersions.TryAdd((registration.MessageType, registration.Lane), registration.ContractVersion);
        }

        return catalog.Consumers.Select(consumer =>
            MessageRegistration.ConsumerOnly(
                consumer.MessageType,
                consumer.Lane,
                messageName: null,
                new MessageConsumerRegistration(
                    consumer.ConsumerType,
                    consumer.Lane,
                    consumer.Identity,
                    consumer.Dispatch
                )
                {
                    MessageBinding = ConsumeMessageBinding.From(consumer.Message),
                    EveryInstance = consumer.EveryInstance,
                    DeclaringModule = consumer.Source,
                    OnSubscriptionEstablished = consumer.OnSubscriptionEstablished,
                    ResponseType = consumer.ResponseType,
                    FailurePolicyFactory = consumer.FailurePolicyFactory,
                    BatchDispatch = consumer.BatchDispatch,
                },
                contractVersions.GetValueOrDefault(
                    (consumer.MessageType, consumer.Lane),
                    MessageOptions.InitialContractVersion
                )
            )
        );
    }

    /// <summary>
    /// Registers the host's consumers from the folded registrations, then, in order: detects identity, Queue, and route
    /// conflicts; applies <c>Tune</c> calls and <c>Headless:Messaging:Consumers:{identity}</c> configuration; and
    /// resolves the <c>ConsumeOnly</c> filter it returns.
    /// </summary>
    private static MessagingConsumeFilter _RegisterConsumers(
        IReadOnlyCollection<MessageRegistration> registrations,
        MessagingOptions options,
        ConsumerRegistry registry,
        MessagingHostControls controls,
        IReadOnlyList<string> transportNames,
        IReadOnlyList<MiddlewareDescriptor> middleware,
        MessageLanePolicy lanePolicy,
        TimeSpan maxOpenDuration
    )
    {
        var registeredKeys =
            new Dictionary<ConsumerRegistrationKey, (ConsumerRegistrationSettings Settings, int Index)>();
        var declaredPolicies = new Dictionary<(string Identity, MessageLane Lane), DeclaredFailurePolicy>();
        var consumers = new List<ConsumerMetadata>();
        var consumersWithoutTopic = new List<string>();

        foreach (var registration in registrations)
        {
            foreach (var consumer in registration.Consumers)
            {
                if (!registry.TryGetTopic(registration.MessageType, out var topic))
                {
                    consumersWithoutTopic.Add(_DescribeMissingTopic(consumer, registration.MessageType));
                    continue;
                }

                if (
                    lanePolicy.TryGetAllowedLane(registration.MessageType, out var allowedLane)
                    && allowedLane != registration.Lane
                )
                {
                    throw new InvalidOperationException(
                        $"Consumer '{consumer.ConsumerIdentity}' "
                            + $"({consumer.ConsumerType.FullName ?? consumer.ConsumerType.Name} in "
                            + $"{_DescribeSource(consumer.DeclaringModule)}) consumes message type "
                            + $"{registration.MessageType.FullName ?? registration.MessageType.Name} on lane "
                            + $"{registration.Lane}, but this host allows it only on lane {allowedLane}. Remove the "
                            + $"consumer, consume it on lane {allowedLane}, or update the message's declared lanes or "
                            + "host restriction."
                    );
                }

                var resolved = options.CreateConsumerMetadata(
                    consumer.ConsumerType,
                    registration.MessageType,
                    topic.Name,
                    consumer.ConsumerIdentity,
                    registration.ContractVersion,
                    registration.Lane
                ) with
                {
                    MessageBinding = consumer.MessageBinding,
                    EveryInstance = consumer.EveryInstance,
                    Dispatch = consumer.Dispatch,
                    BatchDispatch = consumer.BatchDispatch,
                    OnSubscriptionEstablished = consumer.OnSubscriptionEstablished,
                    DeclaringModule = consumer.DeclaringModule,
                    ResponseType = consumer.ResponseType,
                };

                if (lanePolicy.TryGetExcludedNameOwner(resolved.Lane, resolved.MessageName, out var restriction))
                {
                    throw new InvalidOperationException(
                        $"Consumer '{resolved.ConsumerIdentity}' "
                            + $"({resolved.ConsumerType.FullName ?? resolved.ConsumerType.Name} in "
                            + $"{_DescribeSource(resolved.DeclaringModule)}) consumes message name "
                            + $"'{resolved.MessageName}' (type {resolved.MessageType.FullName ?? resolved.MessageType.Name}) "
                            + $"on lane {resolved.Lane}, which is reserved by "
                            + $"{restriction.MessageType.FullName ?? restriction.MessageType.Name} (allowed only on "
                            + $"lane {restriction.AllowedLane}). Use a different message name, remove the consumer, or "
                            + "update the message's declared lanes or host restriction."
                    );
                }

                var policy = _ResolveDeclaredFailurePolicy(consumer, resolved, declaredPolicies);
                resolved = resolved with { FailurePolicy = policy?.Definition };

                var key = new ConsumerRegistrationKey(resolved.MessageName, resolved.Lane, resolved.ConsumerType);
                var settings = new ConsumerRegistrationSettings(
                    resolved.ConsumerIdentity,
                    resolved.MessageContractVersion,
                    resolved.EveryInstance,
                    resolved.ResponseType,
                    policy?.Type,
                    resolved.IsBatch
                );

                if (registeredKeys.TryGetValue(key, out var existing))
                {
                    // A hand-written module may redeclare a generated consumer. An identical redeclaration merges; a
                    // different one would silently lose settings, so it fails naming both.
                    if (existing.Settings != settings)
                    {
                        throw new InvalidOperationException(
                            $"Consumer {resolved.ConsumerType.FullName ?? resolved.ConsumerType.Name} is declared more "
                                + $"than once for message name '{resolved.MessageName}' on lane {resolved.Lane} with "
                                + $"conflicting settings: {existing.Settings} in "
                                + $"{_DescribeSource(consumers[existing.Index].DeclaringModule)} and {settings} in "
                                + $"{_DescribeSource(resolved.DeclaringModule)}. Declare the consumer once, or make every "
                                + "declaration identical."
                        );
                    }

                    // A hand-written redeclaration carries no subscription hook, so whichever declaration came first,
                    // the merged consumer keeps the generated one.
                    if (
                        consumers[existing.Index].OnSubscriptionEstablished is null
                        && resolved.OnSubscriptionEstablished is { } hook
                    )
                    {
                        consumers[existing.Index] = consumers[existing.Index] with { OnSubscriptionEstablished = hook };
                    }

                    continue;
                }

                registeredKeys.Add(key, (settings, consumers.Count));
                consumers.Add(resolved);
            }
        }

        if (consumersWithoutTopic.Count != 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, consumersWithoutTopic));
        }

        // Validate explicitly lane-targeted middleware before ConsumeOnly filtering so excluded-lane registrations fail
        // even when consumers are filtered out. Global and lane-wide middleware remains valid.
        _RejectExcludedLaneMiddleware(middleware, lanePolicy);

        // Tuning never changes the identity, lane, or message a conflict check reads, so its errors are reported only
        // after registration: a conflicting declaration surfaces first.
        var errors = new List<string>();
        var tuned = ConsumerTuningApplier.Apply(consumers, controls, errors);
        _BindTransports(tuned, transportNames, errors);
        _RejectInvalidBatchConsumers(tuned, options.RetryPolicy.InitialDispatchGrace, errors);
        _RejectParkingWithoutSequencing(tuned, errors);
        _RejectUnreachableConsumeMiddleware(tuned, middleware, errors);
        _RejectOverlongOpenDurations(tuned, maxOpenDuration, errors);
        var circuitBreakerKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var consumer in tuned)
        {
            registry.Register(consumer);

            // A Bus identity covering several messages has one entry per message but one circuit, so its override is
            // registered once.
            if (
                consumer.CircuitBreakerOverride is { } circuitBreaker
                && circuitBreakerKeys.Add(CircuitBreakerKeys.For(consumer))
            )
            {
                registry.CircuitBreakers.Register(CircuitBreakerKeys.For(consumer), circuitBreaker);
            }
        }

        if (errors.Count != 0)
        {
            throw new InvalidOperationException(
                $"Messaging tuning is invalid:{Environment.NewLine}{string.Join(Environment.NewLine, errors)}"
            );
        }

        // Resolved against every registered identity, so a filter never makes a message unpublishable.
        return MessagingConsumeFilter.Create(controls.ConsumeOnly, tuned);
    }

    // A consumer never guesses its message's name: a name derived from the type is silently wrong as soon as the publisher
    // chose another one, and the consumer then receives nothing.
    private static string _DescribeMissingTopic(MessageConsumerRegistration consumer, Type messageType)
    {
        return $"Consumer '{consumer.ConsumerIdentity}' ({consumer.ConsumerType.FullName ?? consumer.ConsumerType.Name} "
            + $"in {_DescribeSource(consumer.DeclaringModule)}) handles {messageType.FullName ?? messageType.Name}, but "
            + "this host knows no topic for that type, so it cannot know the name to subscribe to. "
            + MissingTopic.DescribeFix(messageType);
    }

    private static void _RejectOverlongOpenDurations(
        IReadOnlyList<ConsumerMetadata> consumers,
        TimeSpan maxOpenDuration,
        List<string> errors
    )
    {
        // A Bus identity covering several messages has one entry per message but one circuit, so it is reported once.
        foreach (var consumer in consumers.DistinctBy(static x => CircuitBreakerKeys.For(x), StringComparer.Ordinal))
        {
            if (consumer.CircuitBreakerOverride?.OpenDuration is { } openDuration && openDuration > maxOpenDuration)
            {
                errors.Add(
                    $"Consumer '{consumer.ConsumerIdentity}' sets CircuitBreaker.OpenDuration ({openDuration}) greater "
                        + $"than CircuitBreakerOptions.MaxOpenDuration ({maxOpenDuration}), which caps every open "
                        + "duration. Raise MaxOpenDuration or lower the consumer's OpenDuration."
                );
            }
        }
    }

    private static void _RejectExcludedLaneMiddleware(
        IReadOnlyList<MiddlewareDescriptor> middleware,
        MessageLanePolicy lanePolicy
    )
    {
        if (lanePolicy.IsEmpty)
        {
            return;
        }

        foreach (var descriptor in middleware)
        {
            if (descriptor.Scope != MiddlewareScope.Message || descriptor.MessageType is not { } messageType)
            {
                continue;
            }

            if (lanePolicy.TryGetAllowedLane(messageType, out var allowedLane) && descriptor.Lane != allowedLane)
            {
                throw new InvalidOperationException(
                    $"Middleware {descriptor.MiddlewareType.FullName ?? descriptor.MiddlewareType.Name} "
                        + $"({descriptor.Direction}) targets message type {messageType.FullName ?? messageType.Name} "
                        + $"on lane {descriptor.Lane}, but this host allows it only on lane {allowedLane}. Register it "
                        + $"for lane {allowedLane}, remove it, or update the message's declared lanes or host "
                        + "restriction."
                );
            }
        }
    }

    /// <summary>
    /// Checks every consumer's transport binding against the host's <c>AddTransport</c> calls and rewrites it to the
    /// registered spelling, so a binding that differs only in case names the same broker everywhere.
    /// </summary>
    private static void _BindTransports(
        ConsumerMetadata[] tuned,
        IReadOnlyList<string> transportNames,
        List<string> errors
    )
    {
        var reported = new HashSet<string>(StringComparer.Ordinal);

        for (var index = 0; index < tuned.Length; index++)
        {
            var consumer = tuned[index];
            if (consumer.TransportName is not { } bound)
            {
                continue;
            }

            var registered = transportNames.FirstOrDefault(name =>
                string.Equals(name, bound, StringComparison.OrdinalIgnoreCase)
            );

            if (registered is null)
            {
                if (reported.Add(consumer.ConsumerIdentity))
                {
                    errors.Add(
                        $"Consumer '{consumer.ConsumerIdentity}' is bound to transport '{bound}', which this host does "
                            + $"not register. Register it with setup.AddTransport(\"{bound}\"), or bind the consumer to "
                            + "a registered transport."
                    );
                }

                continue;
            }

            // A responder answers on the reply channel of the transport its requester used, and only the default
            // transport opens one.
            if (consumer.IsResponder)
            {
                if (reported.Add(consumer.ConsumerIdentity))
                {
                    errors.Add(
                        $"Responder '{consumer.ConsumerIdentity}' is bound to transport '{registered}'. Request/reply "
                            + "runs on the default transport only, so a responder cannot be bound to a named transport."
                    );
                }

                continue;
            }

            tuned[index] = consumer with { TransportName = registered };
        }
    }

    /// <summary>
    /// Reports every consumer told to park a key it does not order by, which would silently do nothing. The check runs
    /// after all tuning, because sequencing and parking can come from different <c>Tune</c> calls or configuration keys.
    /// </summary>
    private static void _RejectParkingWithoutSequencing(ConsumerMetadata[] tuned, List<string> errors)
    {
        foreach (
            var identity in tuned
                .Where(static x => x is { KeyFailure: KeyFailure.Park, Sequential: false, EveryInstance: false })
                .Select(static x => x.ConsumerIdentity)
                .Distinct(StringComparer.Ordinal)
        )
        {
            errors.Add(
                $"Consumer '{identity}' parks a key after a failure but is not sequential, so it has no key order to "
                    + "keep. Turn on Sequential for it, or set KeyFailure to Release."
            );
        }
    }

    /// <summary>
    /// Reports every batch consumer whose settings the batch dispatch cannot honor. Each identity is reported once per
    /// rule, because tuning applies by identity and every entry of one identity carries the same settings.
    /// </summary>
    /// <remarks>Reads only the registered metadata, so it touches no store or broker.</remarks>
    private static void _RejectInvalidBatchConsumers(
        ConsumerMetadata[] tuned,
        TimeSpan initialDispatchGrace,
        List<string> errors
    )
    {
        foreach (var group in tuned.GroupBy(static x => x.ConsumerIdentity, StringComparer.Ordinal))
        {
            var identity = group.ToArray();
            var batches = Array.FindAll(identity, static x => x.IsBatch);
            if (batches.Length == 0)
            {
                continue;
            }

            var name = group.Key;
            var first = batches[0];

            // The concurrency limit, circuit breaker, and rate limiter belong to the identity, so one identity cannot
            // count batches for some messages and single deliveries for others. A responder answers each request on
            // its own, which a batch cannot do.
            if (Array.Exists(identity, static x => x.IsResponder))
            {
                errors.Add(
                    $"Consumer '{name}' handles messages in batches and also responds to requests. A reply answers one "
                        + "request, so a responder cannot batch; declare the responder under its own identity."
                );
            }
            else if (batches.Length != identity.Length)
            {
                errors.Add(
                    $"Consumer '{name}' implements both IConsume<TMessage> and IConsumeBatch<TMessage>. Its "
                        + "concurrency, circuit breaker, and rate limit apply to the whole identity, so one identity "
                        + "handles every message one at a time or every message in batches; split the consumer."
                );
            }

            if (Array.Exists(batches, static x => x.EveryInstance))
            {
                errors.Add(
                    $"Batch consumer '{name}' is an every-instance consumer. An every-instance subscription has no "
                        + "inbox to batch from; make the consumer competing or consume one message at a time."
                );

                // An every-instance consumer has no inbox, retry, or per-key order, so the rules below cannot apply.
                continue;
            }

            if (first.BatchMaxWait >= initialDispatchGrace)
            {
                errors.Add(
                    $"Batch consumer '{name}' waits up to {first.BatchMaxWait} for a batch, which is not shorter than "
                        + $"RetryPolicy.InitialDispatchGrace ({initialDispatchGrace}). A message still waiting in a batch "
                        + "after that grace is dispatched again as crash recovery; shorten the batch wait or lengthen "
                        + "the grace."
                );
            }

            if (first.Sequential)
            {
                errors.Add(
                    $"Batch consumer '{name}' is also sequential. A batch mixes routing affinity keys, so it cannot "
                        + "keep per-key order; turn off Sequential or consume one message at a time."
                );
            }

            // A member that fails inside a batch is retried on its own through a delayed retry, so a policy without
            // one would end the message on its first failure.
            if (Array.Exists(batches, static x => x.FailurePolicy is not { DelayedRetries: > 0 }))
            {
                errors.Add(
                    $"Batch consumer '{name}' runs under a failure policy with no delayed retries. A message that "
                        + "fails inside a batch is retried on its own later, so the policy needs at least one delayed "
                        + "retry; add one through Tune(...).FailurePolicy(...) or "
                        + $"'{ConsumerTuningApplier.TuningConfigurationSection}:{name}:FailurePolicy:DelayedRetries'."
                );
            }

            if (first.Middleware.Count != 0)
            {
                errors.Add(
                    $"Batch consumer '{name}' is tuned with consume middleware "
                        + $"{string.Join(", ", first.Middleware.Select(static x => x.FullName ?? x.Name))}. "
                        + "Per-message consume middleware never runs around a batch; use "
                        + "Tune(...).UseBatchMiddleware<TMiddleware>() instead."
                );
            }
        }
    }

    /// <summary>
    /// Reports per-message consume middleware registered for a message whose every consumer on that lane batches, so
    /// it could never run.
    /// </summary>
    /// <remarks>
    /// Lane-wide consume middleware is not reported: it still runs for the lane's single-message consumers, and is
    /// skipped for its batch consumers.
    /// </remarks>
    private static void _RejectUnreachableConsumeMiddleware(
        ConsumerMetadata[] tuned,
        IReadOnlyList<MiddlewareDescriptor> middleware,
        List<string> errors
    )
    {
        foreach (
            var descriptor in middleware.Where(static x =>
                x is { Direction: MiddlewareDirection.Consume, Scope: MiddlewareScope.Message, MessageType: not null }
            )
        )
        {
            var consumers = Array.FindAll(tuned, x =>
                x.MessageType == descriptor.MessageType && x.Lane == descriptor.Lane
            );

            // A message nobody consumes on the lane is left alone, as it is for a host without batch consumers.
            if (consumers.Length != 0 && Array.TrueForAll(consumers, static x => x.IsBatch))
            {
                var messageType = descriptor.MessageType!;
                errors.Add(
                    $"Consume middleware {descriptor.MiddlewareType.FullName ?? descriptor.MiddlewareType.Name} is "
                        + $"registered for {messageType.FullName ?? messageType.Name} on lane {descriptor.Lane}, where "
                        + "every consumer of that message handles it in batches, so it would never run. Register batch "
                        + "middleware through AddConsumeBatchMiddlewareFor instead."
                );
            }
        }
    }

    private readonly record struct ConsumerRegistrationKey(string MessageName, MessageLane Lane, Type ConsumerType)
    {
        // Message names are matched case-insensitively at dispatch, so the dedup key must treat case-variant names as
        // identical.
        public bool Equals(ConsumerRegistrationKey other)
        {
            return Lane == other.Lane
                && ConsumerType == other.ConsumerType
                && string.Equals(MessageName, other.MessageName, StringComparison.OrdinalIgnoreCase);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(MessageName), Lane, ConsumerType);
        }
    }

    /// <summary>
    /// Builds the failure policy one declaration names, once per identity, and rejects an identity whose declarations
    /// name different policy types: the policy belongs to the identity, so two messages of one consumer cannot differ.
    /// </summary>
    private static DeclaredFailurePolicy? _ResolveDeclaredFailurePolicy(
        MessageConsumerRegistration consumer,
        ConsumerMetadata resolved,
        Dictionary<(string Identity, MessageLane Lane), DeclaredFailurePolicy> declaredPolicies
    )
    {
        var instance = consumer.FailurePolicyFactory?.Invoke();
        if (consumer.FailurePolicyFactory is not null && instance is null)
        {
            throw new InvalidOperationException(
                $"The failure policy factory of consumer '{resolved.ConsumerIdentity}' in "
                    + $"{_DescribeSource(resolved.DeclaringModule)} returned null."
            );
        }

        var type = instance?.GetType();
        var identityKey = (resolved.ConsumerIdentity, resolved.Lane);

        if (declaredPolicies.TryGetValue(identityKey, out var existing))
        {
            // Two classes sharing one identity is reported by the consumer registry with a more specific message.
            if (existing.ConsumerType == resolved.ConsumerType && existing.Type != type)
            {
                throw new InvalidOperationException(
                    $"Consumer identity '{resolved.ConsumerIdentity}' on lane {resolved.Lane} declares failure policy "
                        + $"{_DescribePolicy(existing.Type)} in {_DescribeSource(existing.Source)} and "
                        + $"{_DescribePolicy(type)} in {_DescribeSource(resolved.DeclaringModule)}. A failure policy "
                        + "belongs to the consumer identity; declare the same policy for every message it consumes."
                );
            }

            if (existing.Type == type)
            {
                return existing.Type is null ? null : existing;
            }
        }

        FailurePolicyDefinition? definition = null;
        if (instance is not null)
        {
            try
            {
                definition = instance.Build();
            }
            catch (ArgumentException exception)
            {
                throw new InvalidOperationException(
                    $"Failure policy {_DescribePolicy(type)} of consumer '{resolved.ConsumerIdentity}' in "
                        + $"{_DescribeSource(resolved.DeclaringModule)} is invalid: {exception.Message}",
                    exception
                );
            }
        }

        var declared = new DeclaredFailurePolicy(type, definition, resolved.ConsumerType, resolved.DeclaringModule);
        declaredPolicies.TryAdd(identityKey, declared);

        return type is null ? null : declared;
    }

    private static string _DescribePolicy(Type? type) => type is null ? "(none)" : type.FullName ?? type.Name;

    private static string _DescribeSource(string? module) => module ?? "a registration outside any module";

    // The response type is a setting: a redeclaration that answers with another type, or not at all, would change what the
    // caller receives.
    private readonly record struct ConsumerRegistrationSettings(
        string ConsumerIdentity,
        string MessageContractVersion,
        bool EveryInstance,
        Type? ResponseType,
        Type? FailurePolicy,
        bool Batch
    );

    /// <summary>The failure policy one consumer identity declares, built once.</summary>
    private sealed record DeclaredFailurePolicy(
        Type? Type,
        FailurePolicyDefinition? Definition,
        Type ConsumerType,
        string? Source
    );

    // A named transport cannot supply the unkeyed Bus. Containers without service introspection defer to capabilities.
    private static bool _HasDefaultBusTransport(IServiceProvider provider) =>
        provider.GetService<IServiceProviderIsService>()?.IsService(typeof(IBusTransport)) ?? true;

    private sealed class OptionalBusAnnouncementGate(IServiceProvider serviceProvider) : IOptionalBusAnnouncementGate
    {
        private readonly Lazy<bool> _isDefaultBusSupported = new(
            () =>
                _HasDefaultBusTransport(serviceProvider)
                && serviceProvider
                    .GetRequiredService<IMessagingCapabilityModel>()
                    .Supports(MessageLane.Bus, MessagingProviderRole.Transport),
            LazyThreadSafetyMode.ExecutionAndPublication
        );

        public bool IsDefaultBusSupported => _isDefaultBusSupported.Value;
    }
}
