// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>Tests for named hybrid cache registration and named tier binding.</summary>
public sealed class NamedHybridCacheTests : HybridCacheTestBase
{
    private (ServiceCollection Services, List<CacheInvalidationMessage> Captured) _CreateBaseServices()
    {
        var services = new ServiceCollection();
        var captured = new List<CacheInvalidationMessage>();
        services.AddSingleton<TimeProvider>(FakeTime);
        services.AddLogging();
        services.AddSingleton<IHybridCacheBackplane>(new CapturingBackplane(captured));
        return (services, captured);
    }

    private static ServiceProvider _BuildProvider(IServiceCollection services) =>
        services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

    private (
        ServiceProvider Provider,
        IInMemoryCache L1,
        InMemoryRemoteCacheAdapter L2,
        List<CacheInvalidationMessage> Captured
    ) _CreateTenantProvider(
        Action<HybridCacheOptions>? configureHybrid = null,
        InMemoryCacheOptions? l1Options = null,
        InMemoryCacheOptions? l2Options = null
    )
    {
        var (services, captured) = _CreateBaseServices();
        var l1 = CreateLocalCache(options: l1Options ?? new InMemoryCacheOptions());
        var l2 = CreateRemoteAdapter(options: l2Options ?? new InMemoryCacheOptions());
        services.AddKeyedSingleton<ICache>("tenant-l1", l1);
        services.AddKeyedSingleton<ICache>("tenant-l2", l2);
        services.AddHeadlessCaching(setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.AddNamed("tenant", instance =>
                instance.UseHybrid(options =>
                {
                    options.LocalCacheName = "tenant-l1";
                    options.RemoteCacheName = "tenant-l2";
                    configureHybrid?.Invoke(options);
                })
            );
        });

        return (_BuildProvider(services), l1, l2, captured);
    }

    private (ServiceProvider Provider, ICache Cache) _CreateLayeredDefaultsTenantCache()
    {
        var (provider, _, _, _) = _CreateTenantProvider(
            configureHybrid: static o =>
                o.DefaultEntryOptions = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(10) },
            l1Options: new InMemoryCacheOptions
            {
                DefaultEntryOptions = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(1) },
            },
            l2Options: new InMemoryCacheOptions
            {
                DefaultEntryOptions = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(2) },
            }
        );
        return (provider, provider.GetRequiredKeyedService<ICache>("tenant"));
    }

    private async Task _AssertTenantBoundAndIdentityPreservedAsync(
        IServiceProvider provider,
        IInMemoryCache l1,
        IRemoteCache l2
    )
    {
        var cache = provider.GetRequiredKeyedService<ICache>("tenant");
        await cache.UpsertAsync("key", "value", TimeSpan.FromMinutes(5), AbortToken);

        (await l1.GetAsync<string>("key", AbortToken)).Value.Should().Be("value");
        (await l2.GetAsync<string>("key", AbortToken)).Value.Should().Be("value");
        var options = provider.GetRequiredService<IOptionsMonitor<HybridCacheOptions>>().Get("tenant");
        options.CacheName.Should().Be("tenant");
        options.InvalidationRoutingName.Should().Be("tenant");
    }

    private sealed class CapturingBackplane(List<CacheInvalidationMessage> sink) : IHybridCacheBackplane
    {
        public ValueTask PublishAsync(CacheInvalidationMessage message, CancellationToken cancellationToken)
        {
            sink.Add(message);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task should_bind_named_tiers_when_named_hybrid()
    {
        // given
        var (provider, l1, l2, _) = _CreateTenantProvider();
        await using var _ = provider;

        // when
        var cache = provider.GetRequiredKeyedService<ICache>("tenant");

        // then
        var hybrid = cache.Should().BeOfType<HybridCache>().Subject;
        hybrid.LocalCache.Should().BeSameAs(l1);

        await hybrid.UpsertAsync("key", "value", TimeSpan.FromMinutes(5), AbortToken);
        (await l1.GetAsync<string>("key", AbortToken)).Value.Should().Be("value");
        (await l2.GetAsync<string>("key", AbortToken)).Value.Should().Be("value");
    }

    // Issue #693: registration name stays authoritative for invalidation routing even if setupAction overrides CacheName.
    [Theory]
    [InlineData(null)]
    [InlineData("attacker-supplied-name")]
    public async Task should_publish_invalidation_with_registration_name_when_named_hybrid(string? cacheNameOverride)
    {
        // given
        var (provider, _, _, captured) = _CreateTenantProvider(options =>
        {
            if (cacheNameOverride is not null)
            {
                options.CacheName = cacheNameOverride;
            }
        });
        await using var _ = provider;
        var cache = provider.GetRequiredKeyedService<ICache>("tenant");

        // when
        await cache.UpsertAsync("key", "value", TimeSpan.FromMinutes(5), AbortToken);

        // then
        captured.Should().ContainSingle(message => message.CacheName == "tenant" && message.Key == "key");
    }

    [Fact]
    public async Task should_route_named_message_to_named_hybrid_when_the_listener_receives_it()
    {
        // given
        var (provider, l1, _, _) = _CreateTenantProvider(static options => options.InstanceId = "node-b");
        await using var _ = provider;
        await l1.UpsertAsync("key", "value", TimeSpan.FromMinutes(5), AbortToken);
        var listener = provider.GetServices<IHybridCacheInvalidationListener>().Should().ContainSingle().Subject;

        // when
        await listener.OnInvalidationAsync(
            new CacheInvalidationMessage
            {
                InstanceId = "node-a",
                CacheName = "tenant",
                Key = "key",
            },
            AbortToken
        );

        // then
        (await l1.GetAsync<string>("key", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_bind_named_tiers_when_nameless_hybrid_options_set()
    {
        // given - the options drive tier binding on the default (nameless) path too
        var (services, _) = _CreateBaseServices();
        var l1 = CreateLocalCache(options: new InMemoryCacheOptions());
        var l2 = CreateRemoteAdapter(options: new InMemoryCacheOptions());
        services.AddKeyedSingleton<ICache>("local-tier", l1);
        services.AddKeyedSingleton<ICache>("remote-tier", l2);
        services.AddHeadlessCaching(setup =>
            setup.UseHybrid(options =>
            {
                options.LocalCacheName = "local-tier";
                options.RemoteCacheName = "remote-tier";
            })
        );
        await using var provider = _BuildProvider(services);

        // when
        var hybrid = provider.GetRequiredService<HybridCache>();

        // then
        hybrid.LocalCache.Should().BeSameAs(l1);
    }

    [Theory]
    [InlineData(false, "broken", "missing-tier", "*LocalCacheName*'missing-tier'*no cache is registered*")]
    [InlineData(true, "bad-shape", "remote-only", $"*LocalCacheName*'remote-only'*{nameof(IInMemoryCache)}*")]
    public async Task should_fail_clearly_when_named_hybrid_tier_is_missing_or_wrong_shape(
        bool registerRemoteAsLocal,
        string instanceName,
        string tierName,
        string expectedPattern
    )
    {
        // given
        var (services, _) = _CreateBaseServices();

        if (registerRemoteAsLocal)
        {
            services.AddKeyedSingleton<ICache>(tierName, CreateRemoteAdapter(options: new InMemoryCacheOptions()));
        }

        services.AddHeadlessCaching(setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.AddNamed(instanceName, instance => instance.UseHybrid(options => options.LocalCacheName = tierName));
        });
        await using var provider = _BuildProvider(services);

        // when
        var act = () => provider.GetRequiredKeyedService<ICache>(instanceName);

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage(expectedPattern);
    }

    [Fact]
    public async Task should_govern_option_less_get_or_add_over_tier_defaults_when_named_hybrid_default_entry_options()
    {
        // given — named tiers carry 1m/2m defaults under a hybrid with a 10m default
        var (provider, cache) = _CreateLayeredDefaultsTenantCache();
        await using var _ = provider;
        var key = Faker.Random.AlphaNumeric(10);
        var factoryCalls = 0;

        ValueTask<string?> factory(CancellationToken _)
        {
            Interlocked.Increment(ref factoryCalls);
            return ValueTask.FromResult<string?>("value");
        }

        // then — option-less surface exposes the hybrid's own default
        cache.DefaultEntryOptions.Should().NotBeNull();
        cache.DefaultEntryOptions.Value.Duration.Should().Be(TimeSpan.FromMinutes(10));

        // when — past both tier defaults (1m/2m) but within the hybrid's 10m default
        await cache.GetOrAddAsync(key, factory, AbortToken);
        FakeTime.Advance(TimeSpan.FromMinutes(4));
        var withinHybridDefault = await cache.GetOrAddAsync(key, factory, AbortToken);

        // then — still fresh
        withinHybridDefault.Value.Should().Be("value");
        factoryCalls.Should().Be(1, "the hybrid's 10-minute default must govern, not the tiers' 1/2-minute defaults");

        // and past the hybrid's default the entry expires
        FakeTime.Advance(TimeSpan.FromMinutes(7));
        await cache.GetOrAddAsync(key, factory, AbortToken);
        factoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task should_beat_hybrid_and_tier_defaults_when_per_call_options()
    {
        // given — layered defaults (1m/2m/10m) and a 30s per-call duration
        var (provider, cache) = _CreateLayeredDefaultsTenantCache();
        await using var _ = provider;
        var key = Faker.Random.AlphaNumeric(10);
        var perCallOptions = new CacheEntryOptions { Duration = TimeSpan.FromSeconds(30) };
        var factoryCalls = 0;

        ValueTask<string?> factory(CancellationToken _)
        {
            Interlocked.Increment(ref factoryCalls);
            return ValueTask.FromResult<string?>("value");
        }

        // when — 40 seconds later: past per-call 30s, within every default
        await cache.GetOrAddAsync(key, factory, perCallOptions, AbortToken);
        FakeTime.Advance(TimeSpan.FromSeconds(40));
        await cache.GetOrAddAsync(key, factory, perCallOptions, AbortToken);

        // then
        factoryCalls.Should().Be(2, "per-call options must beat the hybrid's default and both tier defaults");
    }

    [Fact]
    public async Task should_configure_named_hybrid_with_service_provider_aware_action()
    {
        var (services, _) = _CreateBaseServices();
        var tierNames = new TierNames("tenant-l1", "tenant-l2");
        services.AddSingleton(tierNames);
        var l1 = CreateLocalCache(options: new InMemoryCacheOptions());
        var l2 = CreateRemoteAdapter(options: new InMemoryCacheOptions());
        services.AddKeyedSingleton<ICache>(tierNames.Local, l1);
        services.AddKeyedSingleton<ICache>(tierNames.Remote, l2);
        services.AddHeadlessCaching(setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.AddNamed("tenant", instance =>
                instance.UseHybrid(
                    (options, sp) =>
                    {
                        var names = sp.GetRequiredService<TierNames>();
                        options.LocalCacheName = names.Local;
                        options.RemoteCacheName = names.Remote;
                        options.CacheName = "caller-override";
                    }
                )
            );
        });

        await using var provider = _BuildProvider(services);
        await _AssertTenantBoundAndIdentityPreservedAsync(provider, l1, l2);
    }

    [Fact]
    public async Task should_bind_named_hybrid_from_configuration_and_preserve_registration_identity()
    {
        var (services, _) = _CreateBaseServices();
        var l1 = CreateLocalCache(options: new InMemoryCacheOptions());
        var l2 = CreateRemoteAdapter(options: new InMemoryCacheOptions());
        services.AddKeyedSingleton<ICache>("configured-l1", l1);
        services.AddKeyedSingleton<ICache>("configured-l2", l2);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [nameof(HybridCacheOptions.LocalCacheName)] = "configured-l1",
                    [nameof(HybridCacheOptions.RemoteCacheName)] = "configured-l2",
                    [nameof(HybridCacheOptions.CacheName)] = "caller-override",
                }
            )
            .Build();
        services.AddHeadlessCaching(setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.AddNamed("tenant", instance => instance.UseHybrid(configuration));
        });

        await using var provider = _BuildProvider(services);
        await _AssertTenantBoundAndIdentityPreservedAsync(provider, l1, l2);
    }

    [Fact]
    public async Task should_resolve_named_hybrid_cache_without_explicit_time_provider_registration()
    {
        // given — bare ServiceCollection without TimeProvider, custom default provider, and a named hybrid cache
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHybridCacheBackplane>(new CapturingBackplane([]));
        var l1 = CreateLocalCache(options: new InMemoryCacheOptions());
        var l2 = CreateRemoteAdapter(options: new InMemoryCacheOptions());
        services.AddKeyedSingleton<ICache>("hot-l1", l1);
        services.AddKeyedSingleton<ICache>("hot-l2", l2);
        services.AddHeadlessCaching(setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.AddNamed("hot", instance =>
                instance.UseHybrid(options =>
                {
                    options.LocalCacheName = "hot-l1";
                    options.RemoteCacheName = "hot-l2";
                })
            );
        });

        await using var provider = _BuildProvider(services);

        // when
        var cache = provider.GetRequiredService<ICacheProvider>().GetCache("hot");

        // then
        cache.Should().BeOfType<HybridCache>();
    }

    [Fact]
    public async Task should_resolve_parameterless_named_hybrid_cache_without_configuration_in_di()
    {
        // given — bare ServiceCollection without IConfiguration, default L1/L2 tiers, and parameterless named UseHybrid()
        var (services, _) = _CreateBaseServices();
        var l1 = CreateLocalCache(options: new InMemoryCacheOptions());
        var l2 = CreateRemoteAdapter(options: new InMemoryCacheOptions());
        services.AddSingleton<IInMemoryCache>(l1);
        services.AddSingleton<IRemoteCache>(l2);
        services.AddHeadlessCaching(setup =>
        {
            setup.RegisterDefaultProvider(CacheConstants.MemoryCacheProvider, static _ => { });
            setup.AddNamed("hot", static instance => instance.UseHybrid());
        });

        await using var provider = _BuildProvider(services);

        // when
        var cache = provider.GetRequiredService<ICacheProvider>().GetCache("hot");

        // then
        var hybrid = cache.Should().BeOfType<HybridCache>().Subject;
        hybrid.LocalCache.Should().BeSameAs(l1);
    }

    // Reserved-name rejection is owned by AddHeadlessCaching's AddNamed gate and is covered by
    // Headless.Caching.Tests.Unit/CachingSetupBuilderTests.

    private sealed record TierNames(string Local, string Remote);
}
