// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Checks;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Permissions.Resources;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Permissions;

/// <summary>
/// Extension methods for registering the Headless Permissions management core and its storage provider.
/// </summary>
[PublicAPI]
public static class SetupPermissions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the full Headless Permissions runtime — grant resolution, caching, authorization handlers, and the
        /// <c>PermissionDefinitions</c> seeder — together with the storage provider chosen inside <paramref name="configure"/>.
        /// </summary>
        /// <param name="configure">
        /// Callback that receives a <see cref="HeadlessPermissionsSetupBuilder"/>. Exactly one storage provider must
        /// be registered (e.g. <c>setup.UseEntityFramework&lt;TContext&gt;()</c>); zero or more than one throws
        /// <see cref="InvalidOperationException"/> when the host starts.
        /// </param>
        /// <returns>
        /// A <see cref="HeadlessPermissionsBuilder"/> that exposes the underlying <see cref="IServiceCollection"/>
        /// for further configuration.
        /// </returns>
        /// <exception cref="InvalidOperationException">
        /// Thrown if <paramref name="configure"/> registers zero or more than one storage provider extension, or if
        /// <c>AddHeadlessPermissions</c> has already been called on this <see cref="IServiceCollection"/>.
        /// </exception>
        public HeadlessPermissionsBuilder AddHeadlessPermissions(Action<HeadlessPermissionsSetupBuilder> configure)
        {
            Argument.IsNotNull(configure);

            var setup = new HeadlessPermissionsSetupBuilder(services);
            configure(setup);

            return _AddPermissionsStorageCore(services, setup);
        }

        /// <summary>
        /// Registers <typeparamref name="T"/> as a permission definition provider. The provider is resolved as a
        /// singleton and its <c>Define</c> method is called during the permissions initialization phase to populate
        /// the static permission store.
        /// </summary>
        public IServiceCollection AddPermissionDefinitionProvider<T>()
            where T : class, IPermissionDefinitionProvider
        {
            services.AddSingleton<T>();

            services.Configure<PermissionManagementProvidersOptions>(options => options.DefinitionProviders.Add<T>());

            return services;
        }

        /// <summary>
        /// Registers <typeparamref name="T"/> as an additional grant provider. The provider participates in
        /// AWS IAM-style resolution: every provider is asked, an explicit <c>Prohibited</c> from any of them denies,
        /// and otherwise a <c>Granted</c> from any of them grants. Registration order never decides the outcome; it only
        /// orders <see cref="GrantedPermissionResult.Providers"/>.
        /// </summary>
        public IServiceCollection AddPermissionGrantProvider<T>()
            where T : class, IPermissionGrantProvider
        {
            services.AddSingleton<T>();

            services.Configure<PermissionManagementProvidersOptions>(options =>
            {
                if (!options.GrantProviders.Contains<T>())
                {
                    options.GrantProviders.Add<T>();
                }
            });

            return services;
        }

        private void _AddCoreValueProvider()
        {
            services.Configure<PermissionManagementProvidersOptions>(options =>
            {
                // The app may have added a built-in itself before AddHeadlessPermissions; a second entry would ask it
                // twice on every check.
                options.GrantProviders.TryAdd<RolePermissionGrantProvider>();
                options.GrantProviders.TryAdd<UserPermissionGrantProvider>();
            });

            services.TryAddSingleton<RolePermissionGrantProvider>();
            services.TryAddSingleton<UserPermissionGrantProvider>();
        }
    }

    private static HeadlessPermissionsBuilder _AddPermissionsStorageCore(
        IServiceCollection serviceCollection,
        HeadlessPermissionsSetupBuilder setup
    )
    {
        // Register the management core as part of storage setup so AddHeadlessPermissions is the
        // single entry point. Guarded on IPermissionGrantStore so a repeated AddHeadlessPermissions
        // stays safe (no duplicate value providers / authorization handlers from the non-idempotent
        // registrations in _AddCore).
        if (!serviceCollection.Any(static s => s.ServiceType == typeof(IPermissionGrantStore)))
        {
            serviceCollection.Configure<PermissionManagementOptions, PermissionManagementOptionsValidator>(_ => { });
            _AddCore(serviceCollection, setup);
        }

        serviceCollection.GuardSingleStorageProvider(
            setup.Extensions.Count,
            setup.Extensions.Count == 1 ? setup.Extensions.Single().GetType().FullName ?? "unknown" : "unknown",
            "Headless.Permissions",
            ["UseEntityFramework", "UsePostgreSql", "UseSqlServer"],
            static name => new PermissionsStorageProviderRegistration(name)
        );

        foreach (var extension in setup.Extensions)
        {
            extension.AddServices(serviceCollection);
        }

        return new HeadlessPermissionsBuilder(serviceCollection);
    }

    private static IServiceCollection _AddCore(IServiceCollection services, HeadlessPermissionsSetupBuilder setup)
    {
        services._AddCoreValueProvider();

        // The seeder's retry back-off runs on the system clock, never on a faked app TimeProvider that a test host
        // does not advance.
        services.AddSeeder(static sp =>
            ActivatorUtilities.CreateInstance<PermissionDefinitionsSeeder>(sp, TimeProvider.System)
        );

        // Loads the dynamic definitions after the start, behind readiness, so the first request does not pay for it.
        // It gates itself on the dynamic-store option, which is unknown until options resolve.
        services.AddWarmup<PermissionDefinitionsWarmup>();

        // The definition store keys its cross-instance lock on the application name and the manager stamps
        // its change announcements with the instance id; a host that never registered an identity gets one.
        services.AddHeadlessHostIdentity();

        // The change announcements' wire names are declared rather than convention-derived, so services sharing a
        // broker agree on them whatever naming conventions each configures. Optional on the default transport: inert
        // when messaging is absent, and skipped when the default transport carries no Bus.
        services.ConfigureMessaging(static messaging =>
        {
            messaging.OptionalMessage<PermissionGrantChangedMessage>(
                PermissionGrantChangedMessage.MessageName,
                MessageLanes.Bus,
                "1"
            );
            messaging.OptionalMessage<DynamicPermissionDefinitionsChanged>(
                DynamicPermissionDefinitionsChanged.MessageName,
                MessageLanes.Bus,
                "1"
            );
        });

        services.AddTransient<IGrantPermissionsSeedHelper, GrantPermissionsSeedHelper>();

        services.TryAddSingleton<IPermissionErrorsDescriptor, DefaultPermissionErrorsDescriptor>();

        // Definition Services
        /*
         * 1. You need to provide a storage implementation for `IPermissionDefinitionRecordRepository`
         * 2. Implement `IPermissionDefinitionProvider` to define your permissions in code and use `AddPermissionDefinitionProvider` to register it
         */
        services.TryAddSingleton<IPermissionDefinitionSerializer, PermissionDefinitionSerializer>();
        services.TryAddSingleton<IStaticPermissionDefinitionStore, StaticPermissionDefinitionStore>();
        services.AddStartupValidator<PermissionDefinitionsStartupValidator>();
        services.TryAddSingleton<IDynamicPermissionDefinitionStore>(static sp => new DynamicPermissionDefinitionStore(
            sp.GetRequiredService<IPermissionDefinitionRecordRepository>(),
            sp.GetRequiredService<IStaticPermissionDefinitionStore>(),
            sp.GetRequiredService<IPermissionDefinitionSerializer>(),
            sp.GetRequiredService<ICache>(),
            sp.GetRequiredService<IDistributedLock>(),
            sp.GetRequiredService<IGuidGenerator>(),
            sp.GetRequiredService<IHostIdentityAccessor>(),
            sp.GetRequiredService<IOptions<PermissionManagementOptions>>(),
            sp.GetRequiredService<IOptions<PermissionManagementProvidersOptions>>(),
            sp.GetRequiredService<TimeProvider>(),
            OptionalAnnouncementBus.Resolve(sp)
        ));
        services.TryAddSingleton<IPermissionDefinitionManager, PermissionDefinitionManager>();

        // Value Services
        /*
         * You need to provide a storage implementation for `IPermissionGrantRecordRepository`
         */
        // This registration is the one resolution of the grant cache (the root ICache, or the named one
        // PermissionGrantCacheName selects), shared by the store and by storage providers that evict entries on a
        // direct repository write.
        // ICurrentTenant is a singleton over the ambient tenant, so it is resolved once rather than for every key.
        services.AddSingleton<ICache<PermissionGrantCacheItem>>(sp =>
        {
            var scope = new PermissionGrantCacheScope(sp.GetRequiredService<ICurrentTenant>());

            var options = sp.GetRequiredService<IOptions<PermissionManagementOptions>>().Value;
            var cache = string.IsNullOrEmpty(options.PermissionGrantCacheName)
                ? sp.GetRequiredService<ICache>()
                : sp.GetRequiredService<ICacheProvider>().GetCache(options.PermissionGrantCacheName);

            return new ScopedCache<PermissionGrantCacheItem>(cache, scope.Get);
        });

        // The requirement is the root ICache the tenant-scoped wrapper above delegates to, not
        // ICache<PermissionGrantCacheItem> — that closed generic is registered right here, so probing it
        // would always succeed. This package references only Headless.Caching.Abstractions; ICache itself
        // comes from a caching provider package the host installs.
        services.RequireRegisteredService<ICache>(
            requiredBy: "Headless permissions grant caching",
            remedy: "Call AddHeadlessCaching(...) with a provider (UseInMemory / UseRedis / UseHybrid)."
        );

        services.TryAddSingleton<IPermissionGrantStore, PermissionGrantStore>();
        services.TryAddSingleton<IPermissionGrantProviderManager, PermissionGrantProviderManager>();
        services.TryAddSingleton<IPermissionManager>(_CreatePermissionManager);

        // unit.Permissions: the enlisted writes, resolved by the unit of work from this container. A second, stateless
        // PermissionManager instance, so a host that replaces IPermissionManager keeps the framework's enlisted path.
        services.AddUnitOfWork();
        services.TryAddSingleton<IUnitOfWorkPermissions>(_CreatePermissionManager);

        // One handler for both requirement types, so a combined policy reads every named permission in one call.
        services.AddSingleton<IAuthorizationHandler, PermissionRequirementHandler>();

        // The requirement handlers and the client-config builder evaluate through IAuthorizationService, which a
        // worker host would otherwise lack. AddAuthorizationCore is TryAdd-only, so a host's own registrations win.
        services.AddAuthorizationCore();

        // The grant cache and the client-config builder read ICurrentTenant. Same fallback as Messaging and Jobs: an
        // AsyncLocal-backed tenant, whose Change the builder relies on, replaced by any real tenancy registration.
        services.TryAddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
        services.AddOrReplaceFallbackSingleton<ICurrentTenant, NullCurrentTenant, CurrentTenant>();

        services.TryAddTransient<IAuthorizationPolicyCatalog, AuthorizationPolicyCatalog>();
        services.TryAddTransient<IGrantedPoliciesReader, GrantedPoliciesReader>();

        if (setup.RegisterPermissionNamePolicies)
        {
            // Swap only ASP.NET Core's own default provider, in either registration order: AddAuthorization
            // adds it with TryAdd, so a later call skips once ours is present. A host-registered provider stays.
            services.AddOrReplaceFallbackSingleton<
                IAuthorizationPolicyProvider,
                DefaultAuthorizationPolicyProvider,
                PermissionPolicyProvider
            >();
        }

        return services;
    }

    private static PermissionManager _CreatePermissionManager(IServiceProvider sp) =>
        new(
            sp.GetRequiredService<IPermissionDefinitionManager>(),
            sp.GetRequiredService<IPermissionGrantProviderManager>(),
            sp.GetRequiredService<IPermissionGrantStore>(),
            sp.GetRequiredService<IPermissionErrorsDescriptor>(),
            sp.GetRequiredService<IHostIdentityAccessor>(),
            sp.GetRequiredService<ICurrentTenant>(),
            OptionalAnnouncementBus.Resolve(sp),
            sp.GetService<ILogger<PermissionManager>>()
        );

    private sealed record PermissionsStorageProviderRegistration(string Provider);
}
