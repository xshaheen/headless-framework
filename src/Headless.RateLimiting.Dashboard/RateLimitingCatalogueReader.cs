// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.RateLimiting;

/// <summary>
/// Builds the catalogue from the purpose catalog on each read, because a purpose's quota can change while the host
/// runs, and from the counter store, which registrations fix at startup, so serving it costs no I/O.
/// </summary>
internal sealed class RateLimitingCatalogueReader
{
    public const string NamedStore = "named";
    public const string RemoteStore = "remote";
    public const string DefaultStore = "default";

    private readonly IAttemptPurposeCatalog _catalog;
    private readonly string? _counterStore;
    private readonly string? _cacheName;

    public RateLimitingCatalogueReader(
        IAttemptPurposeCatalog catalog,
        AttemptLimiterOptions options,
        IAttemptLimiter limiter,
        IServiceProvider provider
    )
    {
        _catalog = catalog;

        // Only the built-in limiter's store selection is known: the cache CacheName names, else the remote tier when
        // one is registered, else the default cache. A custom limiter keeps its counters wherever it chooses.
        if (limiter.GetType().Assembly != typeof(IAttemptLimiter).Assembly)
        {
            return;
        }

        if (options.CacheName is { } cacheName)
        {
            _counterStore = NamedStore;
            _cacheName = cacheName;

            return;
        }

        var isRemote = provider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IRemoteCache));
        _counterStore = isRemote ? RemoteStore : DefaultStore;
    }

    public int Count => _catalog.GetPurposes().Count;

    public RateLimitingCatalogue Read()
    {
        RateLimitingPurposeView[] purposes =
        [
            .. _catalog
                .GetPurposes()
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(static pair => new RateLimitingPurposeView(
                    pair.Key,
                    pair.Value.Limit,
                    (long)pair.Value.Window.TotalSeconds
                )),
        ];
        var shortest = purposes.MinBy(static purpose => purpose.WindowSeconds);

        return new RateLimitingCatalogue(purposes, shortest, _counterStore, _cacheName);
    }
}
