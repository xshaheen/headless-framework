// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Headless.Api.Identity;

/// <summary>Registration for shared Basic and API-key credential cache invalidation.</summary>
[PublicAPI]
public static class CredentialCacheRegistrationExtensions
{
    /// <summary>Registers <see cref="CredentialCacheInvalidator"/> using the registered <see cref="IDistributedCache"/>.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="keyPrefix">A key prefix reserved for credential invalidation in this deployment.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    /// <remarks>
    /// <para>
    /// Register an <see cref="IDistributedCache"/> whose reads on every authentication host see completed writes.
    /// Use the same backend and prefix on every host serving these credentials. A local or eventually consistent cache
    /// cannot provide prompt multi-host revocation, and a store that evicts or loses a version before it expires lets
    /// a host keep an entry filled before it. When the registered <see cref="IDistributedCache"/> is not that store,
    /// use the overload that takes a store factory.
    /// </para>
    /// <para>Host startup fails when no <see cref="IDistributedCache"/> is registered.</para>
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="keyPrefix"/> is blank or not a portable key.</exception>
    public static IServiceCollection AddCredentialCacheInvalidation(this IServiceCollection services, string keyPrefix)
    {
        return services.AddCredentialCacheInvalidation(
            keyPrefix,
            static provider =>
                provider.GetService<IDistributedCache>()
                ?? throw new InvalidOperationException(
                    "Credential cache invalidation needs a shared IDistributedCache. Register one, such as "
                        + "AddStackExchangeRedisCache, or pass a store factory to AddCredentialCacheInvalidation."
                )
        );
    }

    /// <summary>Registers <see cref="CredentialCacheInvalidator"/> using the store <paramref name="storeFactory"/> returns.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="keyPrefix">A key prefix reserved for credential invalidation in this deployment.</param>
    /// <param name="storeFactory">
    /// Returns the shared store for versions, for example a keyed <see cref="IDistributedCache"/>. It runs once, when
    /// the invalidator is first resolved.
    /// </param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    /// <remarks>
    /// Use this overload when the application's default <see cref="IDistributedCache"/> is local to the process or
    /// layered over a local cache, such as <c>AddDistributedMemoryCache</c>. The store must expose each completed
    /// write to every authentication host and keep a key until its expiry. Host startup fails when
    /// <paramref name="storeFactory"/> throws or returns <see langword="null"/>.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="keyPrefix"/> is blank or not a portable key.</exception>
    public static IServiceCollection AddCredentialCacheInvalidation(
        this IServiceCollection services,
        string keyPrefix,
        Func<IServiceProvider, IDistributedCache> storeFactory
    )
    {
        Argument.IsNotNull(services);
        Argument.IsNotNullOrWhiteSpace(keyPrefix);
        Argument.IsPortableKey(keyPrefix);
        Argument.IsNotNull(storeFactory);

        services.TryAddSingleton(provider => new CredentialCacheInvalidator(
            storeFactory(provider)
                ?? throw new InvalidOperationException(
                    "The store factory passed to AddCredentialCacheInvalidation returned null."
                ),
            keyPrefix,
            provider.GetRequiredService<ILogger<CredentialCacheInvalidator>>()
        ));
        services.AddStartupValidator<CredentialCacheInvalidationStartupValidator>();

        return services;
    }
}
