// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Checks;
using Headless.Context;
using Headless.Hosting;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Serializer;
using Headless.Settings.Resources;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Settings;

/// <summary>DI registration entry points for the Headless Settings feature.</summary>
public static class SetupSettings
{
    extension(IServiceCollection services)
    {
        /// <summary>Registers the settings management core and applies the caller-supplied storage configuration.</summary>
        /// <param name="configure">Delegate that configures the storage provider and management options via <see cref="HeadlessSettingsSetupBuilder"/>.</param>
        /// <returns>A <see cref="HeadlessSettingsBuilder"/> for further optional configuration.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">More than one storage provider extension is registered.</exception>
        public HeadlessSettingsBuilder AddHeadlessSettings(Action<HeadlessSettingsSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessSettingsSetupBuilder(services);
            configure(setup);

            return _AddSettingsStorageCore(services, setup);
        }

        /// <summary>Registers <typeparamref name="T"/> as a setting definition provider and appends it to the active definition provider list.</summary>
        /// <typeparam name="T">The concrete <see cref="ISettingDefinitionProvider"/> implementation to register.</typeparam>
        /// <returns>The service collection for further registration.</returns>
        public IServiceCollection AddSettingDefinitionProvider<T>()
            where T : class, ISettingDefinitionProvider
        {
            services.TryAddSingleton<T>();

            services.Configure<SettingManagementProvidersOptions>(options => options.DefinitionProviders.TryAdd<T>());

            return services;
        }

        /// <summary>Registers <typeparamref name="T"/> as a setting value provider at the top of the fallback chain, so it has the highest priority.</summary>
        /// <remarks>
        /// The built-in chain is always present, whether this runs before or after <c>AddHeadlessSettings</c>.
        /// Calling this more than once for the same <typeparamref name="T"/> is a no-op. To place a provider lower
        /// in the chain, call <see cref="AddSettingValueProviderBelow{T, THigher}"/>.
        /// </remarks>
        /// <typeparam name="T">The concrete <see cref="ISettingValueReadProvider"/> implementation to register.</typeparam>
        /// <returns>The service collection for further registration.</returns>
        public IServiceCollection AddSettingValueProvider<T>()
            where T : class, ISettingValueReadProvider
        {
            services.TryAddSingleton<T>();

            services.Configure<SettingManagementProvidersOptions>(options => options.ValueProviders.TryAdd<T>());

            return services;
        }

        /// <summary>
        /// Registers <typeparamref name="T"/> as a setting value provider directly below <typeparamref name="THigher"/>
        /// in the fallback chain: a read at <typeparamref name="THigher"/> falls back to <typeparamref name="T"/>, and a
        /// read at <typeparamref name="T"/> falls back to the providers below it.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The position is resolved after every <c>Configure</c> callback has run, so it does not depend on whether
        /// this runs before or after <c>AddHeadlessSettings</c> or the registration of <typeparamref name="THigher"/>.
        /// A provider already in the chain moves to the new position.
        /// </para>
        /// <para>
        /// For example, <c>AddSettingValueProviderBelow&lt;AccountSettingValueProvider, UserSettingValueProvider&gt;()</c>
        /// gives the chain, highest priority first: User, Account, Tenant, Global, Configuration, DefaultValue.
        /// </para>
        /// </remarks>
        /// <typeparam name="T">The concrete <see cref="ISettingValueReadProvider"/> implementation to register.</typeparam>
        /// <typeparam name="THigher">The provider directly above <typeparamref name="T"/>.</typeparam>
        /// <returns>The service collection for further registration.</returns>
        /// <exception cref="InvalidOperationException">
        /// <typeparamref name="T"/> and <typeparamref name="THigher"/> are the same type; or, when the settings options
        /// are first resolved, <typeparamref name="THigher"/> is not in the value provider chain or the relative
        /// placements form a cycle.
        /// </exception>
        public IServiceCollection AddSettingValueProviderBelow<T, THigher>()
            where T : class, ISettingValueReadProvider
            where THigher : class, ISettingValueReadProvider
        {
            if (typeof(T) == typeof(THigher))
            {
                throw new InvalidOperationException(
                    $"Cannot place setting value provider {typeof(T).FullName} below itself."
                );
            }

            services.TryAddSingleton<T>();

            services.Configure<SettingManagementProvidersOptions>(options =>
                options.RelativePlacements.Add((typeof(T), typeof(THigher)))
            );
            services.TryAddEnumerable(
                ServiceDescriptor.Singleton<
                    IPostConfigureOptions<SettingManagementProvidersOptions>,
                    SettingValueProviderOrderPostConfigure
                >()
            );

            return services;
        }

        /// <summary>
        /// Registers an <see cref="ISettingsSnapshot{T}"/>: a <typeparamref name="T"/> bound from Global settings, loaded in
        /// the background without blocking host startup (or on the first <c>GetAsync</c>), and kept current by change
        /// announcements and a backstop re-read.
        /// </summary>
        /// <remarks>
        /// When the host uses messaging, this also registers the every-instance consumer of
        /// <see cref="SettingChangedMessage"/> that reloads snapshots, so the transport must support every-instance Bus
        /// delivery. Without messaging the snapshot refreshes on its backstop interval only.
        /// </remarks>
        /// <typeparam name="T">The type the settings are bound to.</typeparam>
        /// <param name="configure">Names the settings, sets the bind function, and optionally the backstop interval.</param>
        /// <returns>The service collection for further registration.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        /// A snapshot of <typeparamref name="T"/> is already registered, or the builder names no settings or sets no bind
        /// function.
        /// </exception>
        public IServiceCollection AddSettingsSnapshot<T>(Action<SettingsSnapshotBuilder<T>> configure)
        {
            Argument.IsNotNull(configure);

            if (services.IsAdded<ISettingsSnapshot<T>>())
            {
                throw new InvalidOperationException(
                    $"A settings snapshot of {typeof(T).Name} is already registered. Register each type once."
                );
            }

            var builder = new SettingsSnapshotBuilder<T>();
            configure(builder);
            var (names, bind, backstop) = builder.Build();

            services.RequireRegisteredService<ISettingManager>(
                requiredBy: "Headless settings snapshots",
                remedy: "Call AddHeadlessSettings(...) before the host starts."
            );

            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleton(provider => new SettingsSnapshot<T>(
                names,
                bind,
                backstop,
                provider.GetRequiredService<ISettingManager>(),
                provider.GetRequiredService<ISettingDefinitionManager>(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<SettingsSnapshot<T>>>()
            ));
            services.AddSingleton<ISettingsSnapshot<T>>(static provider =>
                provider.GetRequiredService<SettingsSnapshot<T>>()
            );
            services.AddSingleton<ISettingsSnapshotEntry>(static provider =>
                provider.GetRequiredService<SettingsSnapshot<T>>()
            );
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SettingsSnapshotHostedService>());

            // Contributed here rather than by AddHeadlessSettings: an every-instance consumer fails startup on a
            // transport without every-instance support, so only a host that opts into snapshots takes that requirement.
            // Inert without AddHeadlessMessaging; repeated contributions register the module once.
            services.ConfigureMessaging(static messaging => messaging.AddModule<MessagingModule>());

            return services;
        }

        /// <summary>Registers the built-in value providers as services.</summary>
        private void _AddCoreValueProvider()
        {
            // The chain itself is the initial value of SettingManagementProvidersOptions.ValueProviders, so a custom
            // provider registered before AddHeadlessSettings still lands relative to it.
            services.AddSingleton<DefaultValueSettingValueProvider>();
            services.AddSingleton<ConfigurationSettingValueProvider>();
            services.AddSingleton<GlobalSettingValueProvider>();
            services.AddSingleton<TenantSettingValueProvider>();
            services.AddSingleton<UserSettingValueProvider>();
        }
    }

    /// <summary>Validates the storage setup, applies extension services, and returns the <see cref="HeadlessSettingsBuilder"/>.</summary>
    private static HeadlessSettingsBuilder _AddSettingsStorageCore(
        IServiceCollection serviceCollection,
        HeadlessSettingsSetupBuilder setup
    )
    {
        // Register the management core as part of storage setup so AddHeadlessSettings is the
        // single entry point. Guarded on a private marker so a repeated AddHeadlessSettings stays
        // safe without skipping core setup when the app pre-registers its own replaceable services.
        if (!serviceCollection.Any(static s => s.ServiceType == typeof(SettingsCoreRegistration)))
        {
            serviceCollection.AddSingleton<SettingsCoreRegistration>();
            serviceCollection.Configure<SettingManagementOptions, SettingManagementOptionsValidator>(_ => { });
            _AddCore(serviceCollection);
        }

        serviceCollection.GuardSingleStorageProvider(
            setup.Extensions.Count,
            setup.Extensions.Count == 1 ? setup.Extensions.Single().GetType().FullName ?? "unknown" : "unknown",
            "Headless.Settings",
            ["UseEntityFramework", "UsePostgreSql", "UseSqlServer"],
            static name => new SettingsStorageProviderRegistration(name)
        );

        foreach (var extension in setup.Extensions)
        {
            extension.AddServices(serviceCollection);
        }

        return new HeadlessSettingsBuilder(serviceCollection);
    }

    /// <summary>
    /// Registers all core settings services; idempotent when called multiple times via the <c>ISettingManager</c>
    /// guard in the caller. Encrypted settings resolve <c>IFieldEncryptor</c> only when one is read or written, so a
    /// host without them needs no encryption setup.
    /// </summary>
    private static IServiceCollection _AddCore(IServiceCollection services)
    {
        services._AddCoreValueProvider();

        // The seeder's retry back-off runs on the system clock, never on a faked app TimeProvider that a test host
        // does not advance.
        services.AddSeeder(static sp =>
            ActivatorUtilities.CreateInstance<SettingDefinitionsSeeder>(sp, TimeProvider.System)
        );

        // Loads the dynamic definitions after the start, behind readiness, so the first request does not pay for it.
        // It gates itself on the dynamic-store option, which is unknown until options resolve.
        services.AddWarmup<SettingDefinitionsWarmup>();

        // The definition store keys its cross-instance lock on the application name and the manager stamps
        // its change announcements with the instance id; a host that never registered an identity gets one.
        services.AddHeadlessHostIdentity();

        // The change announcement's wire name is declared rather than convention-derived, so services sharing a
        // broker agree on it whatever naming conventions each configures. Optional on the default transport: inert
        // when messaging is absent, and skipped when the default transport carries no Bus.
        services.ConfigureMessaging(static messaging =>
            messaging.OptionalMessage<SettingChangedMessage>(SettingChangedMessage.MessageName, MessageLanes.Bus, "1")
        );

        services.TryAddSingleton<ISettingErrorsDescriptor, DefaultSettingErrorsDescriptor>();
        services.TryAddSingleton<ISettingEncryptionService, SettingEncryptionService>();

        // Definition Services
        /*
         * 1. You need to provide a storage implementation for `ISettingDefinitionRecordRepository`
         * 2. Implement `ISettingDefinitionProvider` to define your settings in code
         *    and use `AddSettingDefinitionProvider` to register it
         */
        services.TryAddSingleton<ISettingDefinitionSerializer, SettingDefinitionSerializer>();
        services.TryAddSingleton<IStaticSettingDefinitionStore, StaticSettingDefinitionStore>();
        services.AddStartupValidator<SettingDefinitionsStartupValidator>();
        services.TryAddSingleton<IDynamicSettingDefinitionStore, DynamicSettingDefinitionStore>();
        services.TryAddSingleton<ISettingDefinitionManager, SettingDefinitionManager>();

        // Value Services
        /*
         * You need to provide a storage implementation for `ISettingValueRecordRepository`
         */
        services.TryAddSingleton<ISettingValueStore, SettingValueStore>();

        // SettingValueStore reads through ICache<SettingValueCacheItem>, and this package references only
        // Headless.Caching.Abstractions — the open-generic ICache<> behind it ships in a provider package
        // the host installs. Without one the host starts clean and the first setting read throws.
        services.RequireRegisteredService<ICache<SettingValueCacheItem>>(
            requiredBy: "Headless settings value caching",
            remedy: "Call AddHeadlessCaching(...) with a provider (UseInMemory / UseRedis / UseHybrid)."
        );

        services.TryAddSingleton<ISettingValueProviderManager, SettingValueProviderManager>();
        services.TryAddSingleton<ISettingManager>(_CreateSettingManager);

        // unit.Settings: the enlisted writes, resolved by the unit of work from this container. A second, stateless
        // SettingManager instance, so a host that replaces ISettingManager keeps the framework's enlisted path.
        services.AddUnitOfWork();
        services.TryAddSingleton<IUnitOfWorkSettings>(_CreateSettingManager);

        // The manager stamps an enlisted write's change announcement with the writing tenant. Same fallback as
        // Permissions, Messaging, and Jobs: an AsyncLocal-backed tenant, replaced by any real tenancy registration.
        services.TryAddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
        services.AddOrReplaceFallbackSingleton<ICurrentTenant, NullCurrentTenant, CurrentTenant>();

        // The User provider reads the current user. A host without HTTP, such as a worker, registers none, so it gets
        // the anonymous user, which holds no user value; Headless.Api.ServiceDefaults replaces this fallback.
        services.TryAddSingleton<ICurrentUser, NullCurrentUser>();
        services.TryAddSingleton<IClientVisibleSettingsReader, ClientVisibleSettingsReader>();

        return services;
    }

    private static SettingManager _CreateSettingManager(IServiceProvider sp) =>
        new(
            sp.GetRequiredService<ISettingDefinitionManager>(),
            sp.GetRequiredService<ISettingValueStore>(),
            sp.GetRequiredService<ISettingValueProviderManager>(),
            sp.GetRequiredService<ISettingEncryptionService>(),
            sp.GetRequiredService<ISettingErrorsDescriptor>(),
            sp.GetRequiredService<IHostIdentityAccessor>(),
            sp.GetRequiredService<ICurrentTenant>(),
            OptionalAnnouncementBus.Resolve(sp),
            sp.GetService<ILogger<SettingManager>>(),
            sp.GetService<IUserTenantResolver>()
        )
        {
            StorageJsonOptions = StorageJson.ForHost(sp),
        };

    private sealed class SettingsCoreRegistration;

    private sealed record SettingsStorageProviderRegistration(string Provider);

    private sealed class SettingValueProviderOrderPostConfigure
        : IPostConfigureOptions<SettingManagementProvidersOptions>
    {
        public void PostConfigure(string? name, SettingManagementProvidersOptions options)
        {
            var placements = options.RelativePlacements;

            if (placements.Count == 0)
            {
                return;
            }

            var providers = options.ValueProviders;
            var latestIndexByProvider = new Dictionary<Type, int>(placements.Count);

            for (var i = 0; i < placements.Count; i++)
            {
                latestIndexByProvider[placements[i].Provider] = i;
            }

            var pending = new List<(Type Provider, Type Higher)>(latestIndexByProvider.Count);

            for (var i = 0; i < placements.Count; i++)
            {
                if (latestIndexByProvider[placements[i].Provider] == i)
                {
                    pending.Add(placements[i]);
                }
            }

            while (pending.Count > 0)
            {
                var pendingProviders = new HashSet<Type>(pending.Count);

                foreach (var (provider, _) in pending)
                {
                    pendingProviders.Add(provider);
                }

                var progressed = false;

                for (var i = 0; i < pending.Count; )
                {
                    var (provider, higher) = pending[i];

                    if (pendingProviders.Contains(higher) || !providers.Contains(higher))
                    {
                        i++;
                        continue;
                    }

                    // The list runs lowest priority first, so the provider's slot is the anchor's current index.
                    providers.Remove(provider);
                    providers.Insert(providers.IndexOf(higher), provider);
                    pending.RemoveAt(i);
                    pendingProviders.Remove(provider);
                    progressed = true;
                }

                if (!progressed)
                {
                    foreach (var (provider, higher) in pending)
                    {
                        if (!pendingProviders.Contains(higher) && !providers.Contains(higher))
                        {
                            throw new InvalidOperationException(
                                $"Cannot place setting value provider {provider.FullName} below {higher.FullName}, "
                                    + "which is not in the setting value provider chain."
                            );
                        }
                    }

                    var (cycleProvider, cycleHigher) = pending[0];
                    throw new InvalidOperationException(
                        $"Cannot place setting value provider {cycleProvider.FullName} below {cycleHigher.FullName} "
                            + "because the relative placements form a cycle."
                    );
                }
            }
        }
    }
}
