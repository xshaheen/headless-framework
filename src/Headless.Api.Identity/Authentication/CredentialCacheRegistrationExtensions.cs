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
    /// <summary>Registers <see cref="CredentialCacheInvalidator"/> using the application's distributed cache.</summary>
    /// <param name="services">The service collection to configure.</param>
    /// <param name="keyPrefix">A key prefix reserved for credential invalidation in this deployment.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    /// <remarks>
    /// Register an <see cref="IDistributedCache"/> whose reads on every authentication host see completed writes.
    /// Use the same backend and prefix on every host serving these credentials. A local or eventually consistent cache
    /// cannot provide prompt multi-host revocation, and a store that evicts or loses a version before it expires lets
    /// a host keep an entry filled before it.
    /// </remarks>
    public static IServiceCollection AddCredentialCacheInvalidation(this IServiceCollection services, string keyPrefix)
    {
        Argument.IsNotNull(services);
        Argument.IsNotNullOrWhiteSpace(keyPrefix);
        Argument.IsPortableKey(keyPrefix);

        services.AddHeadlessGuidGenerator();
        services.TryAddSingleton(provider => new CredentialCacheInvalidator(
            provider.GetService<IDistributedCache>(),
            keyPrefix,
            provider.GetRequiredService<IGuidGenerator>(),
            provider.GetRequiredService<ILogger<CredentialCacheInvalidator>>()
        ));

        return services;
    }
}
