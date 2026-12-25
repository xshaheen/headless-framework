// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Tests;

[Collection(nameof(RedisCacheFixture))]
public sealed class RedisCacheSetupTests(RedisCacheFixture fixture) : TestBase
{
    [Fact]
    public async Task should_register_default_cache_role_key_and_generic_adapters_when_use_redis()
    {
        // given
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHeadlessCaching(setup =>
            setup.UseRedis(options => options.ConnectionMultiplexer = fixture.ConnectionMultiplexer)
        );

        using var host = builder.Build();
        await host.StartAsync(AbortToken);

        // when
        var defaultCache = host.Services.GetRequiredService<ICache>();

        // then - the unkeyed default is the Redis cache, aliased under the remote role key
        defaultCache.Should().BeOfType<RedisCache>();
        host.Services.GetRequiredService<IRemoteCache>().Should().BeSameAs(defaultCache);
        host.Services.GetRequiredKeyedService<ICache>(CacheConstants.RemoteCacheProvider)
            .Should()
            .BeSameAs(defaultCache);

        // then - the generic adapter resolves over the default cache
        host.Services.GetRequiredService<ICache<RedisCacheSetupTests>>().Should().NotBeNull();

        await host.StopAsync(AbortToken);
    }

    [Fact]
    public void should_use_the_registered_multiplexer_when_options_leave_it_unset()
    {
        // given
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var services = new ServiceCollection();
        services.AddSingleton(multiplexer);
        services.AddHeadlessCaching(setup =>
        {
            setup.UseRedis(options => options.KeyPrefix = "default:");
            setup.AddNamed("tenant", instance => instance.UseRedis(options => options.KeyPrefix = "tenant:"));
        });
        using var provider = services.BuildServiceProvider();

        // when
        var monitor = provider.GetRequiredService<IOptionsMonitor<RedisCacheOptions>>();

        // then
        monitor.CurrentValue.ConnectionMultiplexer.Should().BeSameAs(multiplexer);
        monitor.Get("tenant").ConnectionMultiplexer.Should().BeSameAs(multiplexer);
    }

    [Fact]
    public void should_keep_an_explicit_multiplexer_over_the_registered_one()
    {
        // given
        var explicitMultiplexer = Substitute.For<IConnectionMultiplexer>();
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.AddHeadlessCaching(setup =>
            setup.UseRedis(options => options.ConnectionMultiplexer = explicitMultiplexer)
        );
        using var provider = services.BuildServiceProvider();

        // when
        var options = provider.GetRequiredService<IOptions<RedisCacheOptions>>().Value;

        // then
        options.ConnectionMultiplexer.Should().BeSameAs(explicitMultiplexer);
    }

    [Fact]
    public void should_fail_validation_when_no_multiplexer_is_set_or_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessCaching(setup => setup.UseRedis(options => options.KeyPrefix = "default:"));
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IOptions<RedisCacheOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>().WithMessage("*register an IConnectionMultiplexer*");
    }

    [Fact]
    public async Task should_apply_the_configured_default_entry_to_a_call_without_options()
    {
        // given - both default entries come from configuration; the prefixes keep the two caches' keys apart
        var prefix = Faker.Random.AlphaNumeric(12);
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Headless:Caching:Redis:KeyPrefix"] = $"{prefix}:default:",
                ["Headless:Caching:Redis:DefaultEntryOptions:Duration"] = "00:07:00",
                ["Headless:Caching:Redis:tenant:KeyPrefix"] = $"{prefix}:tenant:",
                ["Headless:Caching:Redis:tenant:DefaultEntryOptions:Duration"] = "00:03:00",
            }
        );
        builder.Services.AddSingleton<IConnectionMultiplexer>(fixture.ConnectionMultiplexer);
        builder.Services.AddHeadlessCaching(static setup =>
        {
            setup.UseRedis();
            setup.AddNamed("tenant", static instance => instance.UseRedis());
        });

        using var host = builder.Build();
        await host.StartAsync(AbortToken);
        var defaultCache = host.Services.GetRequiredService<ICache>();
        var namedCache = host.Services.GetRequiredService<ICacheProvider>().GetCache("tenant");

        // when
        await defaultCache.GetOrAddAsync<string>("key", _ => ValueTask.FromResult<string?>("default"), AbortToken);
        await namedCache.GetOrAddAsync<string>("key", _ => ValueTask.FromResult<string?>("named"), AbortToken);

        // then
        (await defaultCache.GetAsync<string>("key", AbortToken)).Value.Should().Be("default");
        (await defaultCache.GetExpirationAsync("key", AbortToken))
            .Should()
            .BeCloseTo(TimeSpan.FromMinutes(7), TimeSpan.FromSeconds(30));
        (await namedCache.GetAsync<string>("key", AbortToken)).Value.Should().Be("named");
        (await namedCache.GetExpirationAsync("key", AbortToken))
            .Should()
            .BeCloseTo(TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(30));

        await host.StopAsync(AbortToken);
    }
}
