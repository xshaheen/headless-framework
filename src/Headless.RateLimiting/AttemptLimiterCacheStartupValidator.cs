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
    /// <inheritdoc/>
    /// <exception cref="MissingRequiredServiceException">The built-in limiter's selected cache has no registration.</exception>
    /// <exception cref="InvalidOperationException">The built-in limiter's selected cache is neither an <see cref="IRemoteCache"/> nor an <see cref="IInMemoryCache"/>.</exception>
    public Task ValidateAsync(CancellationToken cancellationToken)
    {
        // Trigger options validation eagerly so invalid options fail startup even under a custom IAttemptLimiter.
        _ = options.Value;

        // Resolve the active limiter first: a custom IAttemptLimiter keeps its counters wherever it chooses and does
        // not require ICache; the built-in CacheAttemptLimiter resolves IAttemptLimiterStore -> ResolveCache, which
        // validates both registration and single-tier constraints without calling the store.
        _ = limiterName is null
            ? services.GetRequiredService<IAttemptLimiter>()
            : services.GetRequiredKeyedService<IAttemptLimiter>(limiterName);

        return Task.CompletedTask;
    }

    /// <summary>
    /// The cache the built-in limiter counts in: the one <see cref="AttemptLimiterOptions.CacheName"/> names, else the
    /// remote tier when one is registered, else the default cache. It must be registered and single-tier.
    /// </summary>
    /// <exception cref="MissingRequiredServiceException">The selected cache has no registration.</exception>
    /// <exception cref="InvalidOperationException">The selected cache is not single-tier.</exception>
    internal static ICache ResolveCache(
        IServiceProvider provider,
        AttemptLimiterOptions options,
        string? limiterName = null
    )
    {
        var requiredBy = limiterName is null
            ? "Headless attempt limiter counters"
            : $"Headless attempt limiter '{limiterName}' counters";

        ICache cache;
        string selection;

        if (options.CacheName is { } name)
        {
            cache = provider.GetKeyedService<ICache>(name)
                ?? throw _MissingCache(
                    $"attempt limiter cache '{name}'",
                    requiredBy,
                    $"Add setup.AddNamed(\"{name}\", ...) inside AddHeadlessCaching(...), or leave "
                        + $"{_CacheNameOption} null to use the default cache."
                );
            selection = $"The cache registered under the name '{name}' that {_CacheNameOption} names";
        }
        else
        {
            cache = provider.GetService<IRemoteCache>()
                ?? provider.GetService<ICache>()
                ?? throw _MissingCache(
                    "ICache",
                    requiredBy,
                    "Call AddHeadlessCaching(...) with a shared provider (UseRedis, or UseHybrid with AddRedisTier); "
                        + "UseInMemory counts per process."
                );
            selection = "The default cache";
        }

        // Peek reads and operator resets must reach the shared counter. A hybrid answers a failed remote read as a
        // miss (count 0, not locked out) and reports a removal it only queued for replay as done. The remote tier also
        // spares each attempt the hybrid's local write and invalidation broadcast.
        return cache.RequireSingleTier(selection, "Attempt limiter counters", _CacheNameOption);
    }

    private const string _CacheNameOption =
        $"{nameof(AttemptLimiterOptions)}.{nameof(AttemptLimiterOptions.CacheName)}";

    private static MissingRequiredServiceException _MissingCache(string service, string requiredBy, string remedy)
    {
        return new MissingRequiredServiceException(
            $"Headless startup validation failed: {service} is not registered (required by {requiredBy}). {remedy}",
            [new RequiredServiceRegistration(typeof(ICache), requiredBy, remedy)]
        );
    }
}
