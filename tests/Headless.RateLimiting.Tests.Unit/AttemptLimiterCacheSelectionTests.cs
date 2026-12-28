// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Hosting;
using Headless.RateLimiting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Tests;

public sealed class AttemptLimiterCacheSelectionTests : TestBase
{
    private const string _CacheName = "limits";

    private static readonly string _SubjectKey = Convert.ToBase64String(new byte[32]);
    private static readonly AttemptQuota _Quota = new(5, TimeSpan.FromMinutes(1));

    [Fact]
    public async Task should_count_in_the_named_cache_when_cache_name_is_set()
    {
        // given
        await using var provider = _Build(cacheName: _CacheName, addNamedCache: true);
        await _StartAsync(provider);
        var limiter = provider.GetRequiredService<IAttemptLimiter>();

        // when
        await limiter.AcquireAsync("otp-delivery", "+201000000000", _Quota, AbortToken);
        var result = await limiter.AcquireAsync("otp-delivery", "+201000000000", _Quota, AbortToken);

        // then
        result.Count.Should().Be(2);
        var named = provider.GetRequiredKeyedService<ICache>(_CacheName);
        var fallback = provider.GetRequiredService<ICache>();
        (await named.ExistsAsync(result.ResetToken!, AbortToken)).Should().BeTrue();
        (await fallback.ExistsAsync(result.ResetToken!, AbortToken)).Should().BeFalse();

        var store = provider.GetRequiredService<IAttemptLimiterStore>();
        store.Cache.Should().BeSameAs(named);
        store.KeyPrefix.Should().Be("custom-limits");
        store.Fingerprinter.Should().BeSameAs(provider.GetRequiredService<AttemptSubjectFingerprinter>());
        var key = store.GetKey("otp-delivery", "+201000000000");
        key.Should()
            .StartWith(store.KeyPrefix + ":")
            .And.EndWith(store.Fingerprinter.Compute("otp-delivery", "+201000000000"));
        key.Should().NotContain("+201000000000");
        (await store.Cache.TryInsertAsync(key, "seen", _Quota.Window, AbortToken)).Should().BeTrue();
        (await store.Cache.TryInsertAsync(key, "duplicate", _Quota.Window, AbortToken)).Should().BeFalse();
        (await limiter.PeekAsync("otp-delivery", "+201000000000", _Quota, AbortToken)).Count.Should().Be(2);
    }

    [Fact]
    public async Task should_count_in_the_default_cache_when_cache_name_is_null()
    {
        // given
        await using var provider = _Build(cacheName: null, addNamedCache: true);
        await _StartAsync(provider);
        var limiter = provider.GetRequiredService<IAttemptLimiter>();

        // when
        var result = await limiter.AcquireAsync("otp-delivery", "+201000000000", _Quota, AbortToken);

        // then
        var named = provider.GetRequiredKeyedService<ICache>(_CacheName);
        var fallback = provider.GetRequiredService<ICache>();
        (await fallback.ExistsAsync(result.ResetToken!, AbortToken)).Should().BeTrue();
        (await named.ExistsAsync(result.ResetToken!, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_count_in_the_remote_tier_when_cache_name_is_null_and_a_remote_tier_is_registered()
    {
        // given - a hybrid-style host: the default ICache is a different instance from the registered remote tier
        var remote = Substitute.For<IRemoteCache>();
        remote
            .IncrementAsync(Arg.Any<string>(), 1L, Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(1L));
        using var defaultCache = new InMemoryCache(TimeProvider.System, new InMemoryCacheOptions());
        var services = new ServiceCollection();
        services.AddSingleton<ICache>(defaultCache);
        services.AddSingleton(remote);
        services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);
        await using var provider = services.BuildServiceProvider();
        await _StartAsync(provider);

        // when
        var result = await provider
            .GetRequiredService<IAttemptLimiter>()
            .AcquireAsync("otp-delivery", "+201000000000", _Quota, AbortToken);

        // then - the counter skips the hybrid's local tier and its invalidation broadcast
        result.Count.Should().Be(1);
        await remote
            .Received(1)
            .IncrementAsync(result.ResetToken!, 1L, Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        (await defaultCache.ExistsAsync(result.ResetToken!, AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_fail_startup_when_the_named_cache_is_not_registered()
    {
        // given
        await using var provider = _Build(cacheName: "missing", addNamedCache: true);

        // when
        var act = () => _StartAsync(provider);

        // then
        (await act.Should().ThrowAsync<MissingRequiredServiceException>())
            .WithMessage("*attempt limiter cache 'missing' is not registered*setup.AddNamed(\"missing\", ...)*")
            .Which.MissingServices.Should()
            .ContainSingle(missing => missing.ServiceType == typeof(ICache));
    }

    [Fact]
    public async Task should_fail_startup_when_no_default_cache_is_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        (await act.Should().ThrowAsync<MissingRequiredServiceException>()).WithMessage(
            "*ICache is not registered*AddHeadlessCaching*"
        );
    }

    [Fact]
    public async Task should_count_without_a_default_cache_when_the_named_cache_is_registered()
    {
        // given - only a keyed cache: AddHeadlessCaching always registers a default, so register it directly
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ICache>(_CacheName, static (_, _) =>
            new InMemoryCache(TimeProvider.System, new InMemoryCacheOptions())
        );
        services.AddAttemptLimiter(options =>
        {
            options.SubjectKey = _SubjectKey;
            options.CacheName = _CacheName;
        });
        await using var provider = services.BuildServiceProvider();

        // when
        await _StartAsync(provider);
        var result = await provider
            .GetRequiredService<IAttemptLimiter>()
            .AcquireAsync("otp-delivery", "+201000000000", _Quota, AbortToken);

        // then
        result.Count.Should().Be(1);
    }

    [Fact]
    public async Task should_fail_startup_when_the_named_cache_is_multi_tier()
    {
        // given - a cache that is neither tier, the shape a named hybrid instance registers
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(setup => setup.UseInMemory());
        services.AddKeyedSingleton(_CacheName, Substitute.For<ICache>());
        services.AddAttemptLimiter(options =>
        {
            options.SubjectKey = _SubjectKey;
            options.CacheName = _CacheName;
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*'limits'*single-tier*Set AttemptLimiterOptions.CacheName to the remote*");
    }

    [Fact]
    public async Task should_fail_startup_when_the_default_cache_is_multi_tier_and_no_remote_tier_is_registered()
    {
        // given - a default hybrid whose remote tier is a named instance registers no unkeyed IRemoteCache
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICache>());
        services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("The default cache*single-tier*Set AttemptLimiterOptions.CacheName to the remote*");
    }

    [Fact]
    public async Task should_refuse_a_multi_tier_cache_when_the_limiter_is_resolved_without_startup_checks()
    {
        // given
        var services = new ServiceCollection();
        services.AddSingleton(Substitute.For<ICache>());
        services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);
        await using var provider = services.BuildServiceProvider();

        // when
        var resolve = () => provider.GetRequiredService<IAttemptLimiter>();

        // then
        resolve.Should().Throw<InvalidOperationException>().WithMessage("*single-tier*");
    }

    [Fact]
    public async Task should_start_when_the_named_cache_is_a_remote_tier()
    {
        // given - the default is multi-tier, but the limiter never selects it
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ICache>());
        services.AddKeyedSingleton<ICache>(_CacheName, Substitute.For<IRemoteCache>());
        services.AddAttemptLimiter(options =>
        {
            options.SubjectKey = _SubjectKey;
            options.CacheName = _CacheName;
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_start_with_only_a_remote_tier_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IRemoteCache>());
        services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_start_when_the_default_cache_is_in_memory()
    {
        // given
        await using var provider = _Build(cacheName: null, addNamedCache: false);

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task should_refuse_a_blank_cache_name(string cacheName)
    {
        // given
        await using var provider = _Build(cacheName, addNamedCache: false);

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().ThrowAsync<Microsoft.Extensions.Options.OptionsValidationException>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_start_without_icache_when_a_custom_attempt_limiter_is_registered(bool registerBefore)
    {
        // given - custom IAttemptLimiter with no ICache registered at all (e.g., SQL-backed limiter + dashboard)
        var customLimiter = Substitute.For<IAttemptLimiter>();
        var services = new ServiceCollection();
        services.AddLogging();

        if (registerBefore)
        {
            services.AddSingleton(customLimiter);
        }

        services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);

        if (!registerBefore)
        {
            services.AddSingleton(customLimiter);
        }

        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().NotThrowAsync();
        provider.GetRequiredService<IAttemptLimiter>().Should().BeSameAs(customLimiter);
    }

    [Fact]
    public async Task should_start_without_icache_when_a_custom_keyed_attempt_limiter_is_registered()
    {
        // given
        var customLimiter = Substitute.For<IAttemptLimiter>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedSingleton("custom", customLimiter);
        services.AddKeyedAttemptLimiter("custom", options =>
        {
            options.SubjectKey = _SubjectKey;
            options.CacheName = "unused-cache";
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().NotThrowAsync();
        provider.GetRequiredKeyedService<IAttemptLimiter>("custom").Should().BeSameAs(customLimiter);
    }

    private static ServiceProvider _Build(string? cacheName, bool addNamedCache)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(setup =>
        {
            setup.UseInMemory();

            if (addNamedCache)
            {
                setup.AddNamed(_CacheName, i => i.UseInMemory(_ => { }));
            }
        });
        services.AddAttemptLimiter(options =>
        {
            options.SubjectKey = _SubjectKey;
            options.CacheName = cacheName;
            options.KeyPrefix = "custom-limits";
        });

        return services.BuildServiceProvider();
    }

    private static async Task _StartAsync(IServiceProvider provider)
    {
        foreach (var service in provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
        {
            await service.StartingAsync(AbortToken);
        }
    }
}
