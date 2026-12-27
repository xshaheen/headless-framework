// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Settings;

/// <summary>
/// The cache setting values live in, resolved once from <see cref="SettingManagementOptions.SettingValueCacheName"/>
/// so the value store that reads it and the storage providers that evict from it always use the same instance.
/// </summary>
internal sealed class SettingValueCache(ICache<SettingValueCacheItem> cache)
{
    public ICache<SettingValueCacheItem> Cache { get; } = cache;

    public static SettingValueCache Create(IServiceProvider services)
    {
        var options = services.GetRequiredService<IOptions<SettingManagementOptions>>().Value;
        var cache = string.IsNullOrEmpty(options.SettingValueCacheName)
            ? services.GetRequiredService<ICache<SettingValueCacheItem>>()
            : new Cache<SettingValueCacheItem>(
                services.GetRequiredService<ICacheProvider>().GetCache(options.SettingValueCacheName)
            );

        return new SettingValueCache(cache);
    }
}
