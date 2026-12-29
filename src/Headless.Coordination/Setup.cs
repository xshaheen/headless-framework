// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Headless.ConfigurationSchema;
using Headless.Context;
using Headless.Coordination;
using Headless.Hosting;
using Headless.Serializer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

[assembly: ConfigurationSchema(CoordinationOptions.SectionPath, typeof(CoordinationOptions))]

namespace Headless.Coordination;

/// <summary>
/// Extension methods on <see cref="IServiceCollection"/> for registering Headless coordination services.
/// </summary>
public static class SetupCoordinationCore
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers Headless coordination with the provider configured inside <paramref name="configure"/>.
        /// Exactly one <c>Use*</c> call (for example <c>UsePostgreSql</c>, <c>UseRedis</c>, <c>UseSqlite</c>,
        /// <c>UseSqlServer</c>) must be made inside the delegate; zero or multiple providers throw
        /// <see cref="InvalidOperationException"/> at startup.
        /// </summary>
        /// <param name="configure">Delegate that selects the provider and optionally adjusts <see cref="CoordinationOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the delegate registers zero or more than one provider, or when coordination has
        /// already been registered with a different provider.
        /// </exception>
        public IServiceCollection AddHeadlessCoordination(Action<HeadlessCoordinationSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessCoordinationSetupBuilder(services);
            configure(setup);

            return _AddCoordinationProviderCore(services, setup);
        }

        /// <summary>
        /// Registers <typeparamref name="TReclaimer"/> as a singleton and hosts a dead-owner recovery bridge that
        /// drives it: the bridge calls <see cref="IDeadOwnerReclaimer.ReclaimAsync"/> when a node of this cluster
        /// leaves, and from a periodic liveness-snapshot reconcile that catches a death whose <c>NodeLeft</c> event was
        /// missed. Calling it again for the same <typeparamref name="TReclaimer"/> adds no second reclaimer or bridge;
        /// each distinct reclaimer type gets its own bridge and logger category.
        /// </summary>
        /// <remarks>
        /// The bridge resolves <see cref="INodeMembership"/> when the host starts. Register a coordination provider
        /// with <see cref="AddHeadlessCoordination"/>, or a <see cref="NullNodeMembership"/> fallback, under which the
        /// bridge sees no node leave and no dead node and never calls the reclaimer.
        /// </remarks>
        /// <typeparam name="TReclaimer">The reclaimer that releases the resources a dead node owned.</typeparam>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        public IServiceCollection AddDeadOwnerReclaimer<TReclaimer>()
            where TReclaimer : class, IDeadOwnerReclaimer
        {
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<TReclaimer>();
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, DeadOwnerRecoveryBridge<TReclaimer>>()
            );

            return services;
        }

        /// <summary>
        /// Returns whether these registrations hold the coordination membership without its heartbeat service, as
        /// <see cref="HeadlessCoordinationSetupBuilder.DisableMembershipHeartbeat"/> leaves them. A feature whose
        /// work is fenced by this node's membership calls it during registration to refuse a node that would never
        /// beat: peers read such a node as dead after <see cref="CoordinationOptions.DeadThreshold"/> and reclaim
        /// its work while it keeps running.
        /// </summary>
        /// <remarks>
        /// Reads the service descriptors only, so call it after <see cref="AddHeadlessCoordination"/>. Returns
        /// <see langword="false"/> when coordination is not registered, such as on a host that registers its own
        /// <see cref="INodeMembership"/> instead: that membership owns its own liveness.
        /// </remarks>
        /// <returns>
        /// <see langword="true"/> when the coordination membership is registered without its heartbeat service;
        /// otherwise <see langword="false"/>.
        /// </returns>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public bool IsMembershipHeartbeatDisabled()
        {
            return services.Any(static d => d.ServiceType == typeof(MembershipService))
                && !services.Any(static d => d.ServiceType == typeof(MembershipHeartbeatBackgroundService));
        }

        /// <summary>
        /// Registers the coordination core services over <typeparamref name="TStore"/> as the membership store. A
        /// provider package calls it from its <see cref="ICoordinationProviderOptionsExtension.AddServices"/>, which
        /// <see cref="HeadlessCoordinationSetupBuilder.RegisterExtension"/> hands to <see cref="AddHeadlessCoordination"/>,
        /// so the setup builder's options, its single-provider check, and
        /// <see cref="HeadlessCoordinationSetupBuilder.DisableMembershipHeartbeat"/> apply to a custom store exactly as
        /// they do to a shipped one.
        /// </summary>
        /// <remarks>
        /// It registers no membership heartbeat: <see cref="AddHeadlessCoordination"/> adds that service unless the host
        /// disables it. It binds no <see cref="CoordinationOptions"/> source; the setup builder's
        /// <c>ConfigureOptions</c> overloads do.
        /// </remarks>
        /// <typeparam name="TStore">The concrete membership store implementation to register.</typeparam>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        [EditorBrowsable(EditorBrowsableState.Never)]
        public IServiceCollection AddCoordinationCore<TStore>()
            where TStore : class, IMembershipStore
        {
            services.AddOptions<CoordinationOptions, CoordinationOptionsValidator>();

            return services._AddCoordinationCore<TStore>();
        }

        private IServiceCollection _AddCoordinationCore<TStore>()
            where TStore : class, IMembershipStore
        {
            services.TryAddSingleton<TStore>();

            return services._AddCoordinationCore(static provider => provider.GetRequiredService<TStore>());
        }

        private IServiceCollection _AddCoordinationCore(Func<IServiceProvider, IMembershipStore> storeFactory)
        {
            services.AddSingletonOptionValue<CoordinationOptions>();

            // Environments sharing one Redis keep their membership keys apart. Relational stores do not read the key
            // prefix; they keep clusters apart by cluster name.
            services.ApplyHeadlessPrefix<CoordinationOptions>(
                static (options, prefix) => options.KeyPrefix = prefix + ":" + options.KeyPrefix
            );

            // Keyed so the stored node format never follows the host's IJsonOptionsProvider or global IJsonSerializer;
            // a consumer overrides it only by pre-registering a serializer under this key. The default provider keeps
            // metadata keys as written, so every peer reads back the key the node published.
            services.TryAddKeyedSingleton<IJsonSerializer>(
                CoordinationOptions.JsonSerializerServiceKey,
                static (_, _) => new SystemJsonSerializer(new DefaultJsonOptionsProvider())
            );

            services.TryAddSingleton(TimeProvider.System);
            // The fence and beat pacing race the store's own dead deadline, so they keep real time even under a
            // registered fake app clock.
            services.TryAddKeyedSingleton(CoordinationRealTimeClock.ServiceKey, TimeProvider.System);
            services.AddHeadlessGuidGenerator();
            services.AddHeadlessHostIdentity();
            services.TryAddSingleton<INodeIdProvider, DefaultNodeIdProvider>();
            services.TryAddSingleton<MembershipEventSource>();
            services.TryAddSingleton<IMembershipEventSource>(static sp =>
                sp.GetRequiredService<MembershipEventSource>()
            );
            services.TryAddSingleton<IMembershipEventLog>(static sp => sp.GetRequiredService<MembershipEventSource>());

            services.TryAddSingleton(static sp => new ClusterDutyRegistry(sp.GetRequiredService<TimeProvider>()));

            services.TryAddSingleton<MembershipService>(sp => new MembershipService(
                storeFactory(sp),
                sp.GetRequiredService<INodeIdProvider>(),
                sp.GetRequiredService<CoordinationOptions>(),
                sp.GetRequiredService<MembershipEventSource>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredKeyedService<TimeProvider>(CoordinationRealTimeClock.ServiceKey),
                sp.GetService<IHostApplicationLifetime>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MembershipService>>(),
                sp.GetRequiredService<ClusterDutyRegistry>()
            ));

            // AddSingleton (not TryAdd) so this real membership wins by last-registration even when a consumer
            // package registered a NullNodeMembership fallback first (e.g. Headless.Messaging). Coordination is the
            // stronger, explicit provider and should always replace the null default. A custom INodeMembership must
            // therefore be registered AFTER AddHeadlessCoordination to take effect.
            services.AddSingleton<INodeMembership>(static sp => sp.GetRequiredService<MembershipService>());

            // AddSingleton for the same reason: it replaces the LocalClusterDutyElection fallback that Jobs and
            // Messaging register. The heartbeat is looked up on first resolve because the setup builder adds it after
            // this core.
            services.AddSingleton<IClusterDutyElection>(static sp => new MembershipClusterDutyElection(
                sp.GetRequiredService<ClusterDutyRegistry>(),
                sp.GetRequiredService<MembershipService>(),
                sp.GetRequiredService<CoordinationOptions>(),
                sp.GetRequiredService<TimeProvider>(),
                heartbeatEnabled: sp.GetService<IMembershipHeartbeat>() is not null,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MembershipClusterDutyElection>>()
            ));

            return services;
        }

        private IServiceCollection _AddMembershipHeartbeat()
        {
            // Every wait here runs on the same real-time clock as the self-fence, so beats keep pace with the deadline
            // they renew, and a test host that freezes its app clock still beats, registers, and stops.
            services.TryAddSingleton(static sp => new MembershipHeartbeatBackgroundService(
                sp.GetRequiredService<MembershipService>(),
                sp.GetRequiredService<MembershipEventSource>(),
                sp.GetRequiredService<CoordinationOptions>(),
                sp.GetRequiredKeyedService<TimeProvider>(CoordinationRealTimeClock.ServiceKey),
                [.. sp.GetServices<INodeDrainParticipant>()],
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MembershipHeartbeatBackgroundService>>()
            ));

            services.TryAddSingleton<IMembershipHeartbeat>(static sp =>
                sp.GetRequiredService<MembershipHeartbeatBackgroundService>()
            );

            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IHostedService, MembershipHeartbeatBackgroundService>(static sp =>
                    sp.GetRequiredService<MembershipHeartbeatBackgroundService>()
                )
            );

            return services;
        }
    }

    private static IServiceCollection _AddCoordinationProviderCore(
        IServiceCollection services,
        HeadlessCoordinationSetupBuilder setup
    )
    {
        if (setup.Extensions.Count != 1)
        {
            throw new InvalidOperationException(
                setup.Extensions.Count == 0
                    ? "Headless.Coordination requires exactly one provider. Call one of `UsePostgreSql`, `UseRedis`, `UseSqlite`, or `UseSqlServer`."
                    : "Headless.Coordination requires exactly one provider. Multiple providers were configured."
            );
        }

        if (services.Any(static descriptor => descriptor.ServiceType == typeof(CoordinationProviderRegistration)))
        {
            throw new InvalidOperationException(
                "Headless.Coordination requires exactly one provider. Multiple providers were configured."
            );
        }

        var extension = setup.Extensions.Single();
        var providerName = extension.ProviderName;
        var heartbeatEnabled = setup.RegisterMembershipHeartbeat;
        services.AddSingleton(new CoordinationProviderRegistration(providerName));

        extension.AddServices(services);

        if (heartbeatEnabled)
        {
            services._AddMembershipHeartbeat();
        }

        // Built from options on first resolve, so it reads the bound values and costs no store round trip.
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<CoordinationOptions>();

            return new CoordinationClusterSummary
            {
                ClusterName = options.ClusterName,
                ProviderName = providerName,
                Role = options.Role,
                HeartbeatInterval = options.HeartbeatInterval,
                SuspicionThreshold = options.SuspicionThreshold,
                DeadThreshold = options.DeadThreshold,
                DeadRetentionWindow = options.DeadRetentionWindow,
                SelfFenceMargin = SelfFenceMargin.Resolve(options),
                MembershipHeartbeatEnabled = heartbeatEnabled,
            };
        });

        return services;
    }

    private sealed record CoordinationProviderRegistration(string Provider);
}
