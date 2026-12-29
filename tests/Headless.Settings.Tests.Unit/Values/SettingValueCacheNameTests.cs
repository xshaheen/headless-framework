// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Values;

/// <summary>
/// <see cref="SettingManagementOptions.SettingValueCacheName"/> selects the cache the value store reads and writes;
/// without it, the store stays on the default cache.
/// </summary>
public sealed class SettingValueCacheNameTests : TestBase
{
    private const string _CacheName = "settings";

    // A file under the test output: schema provisioning and store calls must reach the same database.
    private readonly string _databasePath = Path.Combine(AppContext.BaseDirectory, $"settings-{Guid.NewGuid():N}.db");

    [Theory]
    [InlineData(_CacheName)]
    [InlineData(null)]
    [InlineData("")]
    public async Task should_read_write_and_invalidate_values_in_the_selected_cache(string? cacheName)
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(TimeProvider.System);
        services.AddHeadlessGuidGenerator();
        services.AddSingleton(Substitute.For<IDistributedLock>());
        services.AddHeadlessCaching(setup =>
        {
            setup.UseInMemory();
            setup.AddNamed(_CacheName, instance => instance.UseInMemory());
        });
        services.AddHeadlessSettings(setup =>
        {
            setup.ConfigureOptions(options => options.SettingValueCacheName = cacheName);
            setup.UseSqlite($"Data Source={_databasePath};Pooling=False");
        });
        await using var provider = services.BuildServiceProvider();

        foreach (var source in provider.GetServices<IResourceProvisionerSource>())
        {
            foreach (var provisioner in await source.GetProvisionersAsync(AbortToken))
            {
                await provisioner.ProvisionAsync(AbortToken);
            }
        }

        var defaultCache = provider.GetRequiredService<ICache>();
        var namedCache = provider.GetRequiredService<ICacheProvider>().GetCache(_CacheName);
        var (selected, other) = string.Equals(cacheName, _CacheName, StringComparison.Ordinal)
            ? (namedCache, defaultCache)
            : (defaultCache, namedCache);
        var store = provider.GetRequiredService<ISettingValueStore>();
        var key = SettingValueCacheItem.CalculateCacheKey("Theme", "Tenant", "t1");

        async Task<string?> cachedAsync(ICache cache) =>
            (await cache.GetAsync<SettingValueCacheItem>(key, AbortToken)).Value?.Value;

        // when - the store writes
        await store.SetAsync("Theme", "dark", "Tenant", "t1", AbortToken);

        // then
        (await cachedAsync(selected)).Should().Be("dark");
        (await other.ExistsAsync(key, AbortToken)).Should().BeFalse();

        // when - the store updates
        await store.SetAsync("Theme", "light", "Tenant", "t1", AbortToken);

        // then
        (await cachedAsync(selected)).Should().Be("light");
        (await store.GetOrDefaultAsync("Theme", "Tenant", "t1", AbortToken)).Should().Be("light");
        (await other.ExistsAsync(key, AbortToken)).Should().BeFalse();

        // when - a delete invalidates
        await store.DeleteAsync("Theme", "Tenant", "t1", AbortToken);

        // then
        (await cachedAsync(selected)).Should().BeNull();
        (await other.ExistsAsync(key, AbortToken)).Should().BeFalse();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        File.Delete(_databasePath);
        await base.DisposeAsyncCore();
    }
}
