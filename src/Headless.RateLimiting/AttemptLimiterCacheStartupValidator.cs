// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.RateLimiting;

/// <summary>
/// Fails startup when the cache <see cref="AttemptLimiterOptions.CacheName"/> selects is not registered, or is a
/// multi-tier (hybrid) cache, so a missing provider, a misspelled instance name, or a cache that hides remote failures
/// refuses the start instead of failing or misreporting the first attempt.
/// </summary>
/// <param name="options">The options of the limiter to check.</param>
/// <param name="services">The host's container.</param>
/// <param name="limiterName">The key of the limiter to check, or <see langword="null"/> for the default one.</param>
internal sealed class AttemptLimiterCacheStartupValidator(
    IOptions<AttemptLimiterOptions> options,
    IServiceProvider services,
    string? limiterName = null
) : IHeadlessStartupValidator
{
    private readonly string _requiredBy = limiterName is null
        ? "Headless attempt limiter counters"
        : $"Headless attempt limiter '{limiterName}' counters";

    /// <inheritdoc/>
    /// <exception cref="MissingRequiredServiceException">The selected cache has no registration.</exception>
    /// <exception cref="InvalidOperationException">The selected cache is neither an <see cref="IRemoteCache"/> nor an <see cref="IInMemoryCache"/>.</exception>
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        // Probe the registration before resolving anything, so a missing cache is reported as missing rather than as
        // whatever the container throws for it.
        var cacheName = options.Value.CacheName;

        if (cacheName is null)
        {
            var isService = services.GetRequiredService<IServiceProviderIsService>();

            if (!isService.IsService(typeof(IRemoteCache)) && !isService.IsService(typeof(ICache)))
            {
                _Throw(
                    "ICache",
                    "Call AddHeadlessCaching(...) with a shared provider (UseRedis, or UseHybrid with AddRedisTier); "
                        + "UseInMemory counts per process."
                );
            }
        }
        else if (
            !services.GetRequiredService<IServiceProviderIsKeyedService>().IsKeyedService(typeof(ICache), cacheName)
        )
        {
            _Throw(
                $"attempt limiter cache '{cacheName}'",
                $"Add setup.AddNamed(\"{cacheName}\", ...) inside AddHeadlessCaching(...), or leave "
                    + $"{nameof(AttemptLimiterOptions)}.{nameof(AttemptLimiterOptions.CacheName)} null to use the "
                    + "default cache."
            );
        }

        // A cache's tier is only known from the instance, so resolve it, through the limiter: the built-in limiter's
        // factory refuses a multi-tier cache, and a custom limiter keeps its counters wherever it chooses. Resolving
        // makes no call to the store.
        _ = limiterName is null
            ? services.GetRequiredService<IAttemptLimiter>()
            : services.GetRequiredKeyedService<IAttemptLimiter>(limiterName);

        return Task.CompletedTask;
    }

    /// <summary>
    /// The cache the built-in limiter counts in: the one <see cref="AttemptLimiterOptions.CacheName"/> names, else the
    /// remote tier when one is registered, else the default cache. It must be single-tier.
    /// </summary>
    /// <exception cref="InvalidOperationException">The selected cache is missing or is not single-tier.</exception>
    internal static ICache ResolveCache(IServiceProvider provider, AttemptLimiterOptions options)
    {
        // Peek reads and operator resets must reach the shared counter. A hybrid answers a failed remote read as a
        // miss (count 0, not locked out) and reports a removal it only queued for replay as done. The remote tier also
        // spares each attempt the hybrid's local write and invalidation broadcast.
        var (cache, selection) = options.CacheName is { } name
            ? (
                provider.GetRequiredKeyedService<ICache>(name),
                $"The cache registered under the name '{name}' that {_CacheNameOption} names"
            )
            : (provider.GetRemoteOrDefaultCache(), "The default cache");

        return cache.RequireSingleTier(selection, "Attempt limiter counters", _CacheNameOption);
    }

    private const string _CacheNameOption =
        $"{nameof(AttemptLimiterOptions)}.{nameof(AttemptLimiterOptions.CacheName)}";

    private void _Throw(string service, string remedy)
    {
        throw new MissingRequiredServiceException(
            $"Headless startup validation failed: {service} is not registered (required by {_requiredBy}). {remedy}",
            [new RequiredServiceRegistration(typeof(ICache), _requiredBy, remedy)]
        );
    }
}
