// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Hosting;
using Headless.RateLimiting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Tests;

public sealed class KeyedAttemptLimiterTests : TestBase
{
    private const string _Security = "security";
    private const string _SecurityCache = "security-limits";
    private const string _Subject = "+201000000000";

    private static readonly string _SubjectKey = Convert.ToBase64String(new byte[32]);
    private static readonly string _OtherSubjectKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());
    private static readonly AttemptQuota _Quota = new(2, TimeSpan.FromMinutes(1))
    {
        Lockout = TimeSpan.FromMinutes(15),
    };

    [Fact]
    public async Task should_count_the_default_and_keyed_limiters_apart_in_their_own_caches()
    {
        // given - the same subject key and prefix, so only the cache separates the counters
        await using var provider = _Build();
        await _StartAsync(provider);
        var edge = provider.GetRequiredService<IAttemptLimiter>();
        var security = provider.GetRequiredKeyedService<IAttemptLimiter>(_Security);

        // when
        await edge.AcquireAsync("sign-in", _Subject, _Quota, AbortToken);
        await edge.AcquireAsync("sign-in", _Subject, _Quota, AbortToken);
        var refused = await edge.AcquireAsync("sign-in", _Subject, _Quota, AbortToken);
        var allowed = await security.AcquireAsync("sign-in", _Subject, _Quota, AbortToken);

        // then
        refused.IsAllowed.Should().BeFalse();
        allowed.IsAllowed.Should().BeTrue();
        allowed.Count.Should().Be(1);

        (await edge.ResetAsync("sign-in", _Subject, _Quota, AbortToken)).Should().BeTrue();
        (await security.PeekAsync("sign-in", _Subject, _Quota, AbortToken)).Count.Should().Be(1);

        var edgeStore = provider.GetRequiredService<IAttemptLimiterStore>();
        var securityStore = provider.GetRequiredKeyedService<IAttemptLimiterStore>(_Security);
        edgeStore.Cache.Should().BeSameAs(provider.GetRequiredService<ICache>());
        securityStore.Cache.Should().BeSameAs(provider.GetRequiredKeyedService<ICache>(_SecurityCache));
    }

    [Fact]
    public async Task should_bind_a_remote_named_cache_to_a_keyed_limiter()
    {
        // given - the shape a named Redis instance registers
        var remote = Substitute.For<IRemoteCache>();
        remote
            .IncrementAsync(Arg.Any<string>(), 1L, Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(1L));
        var services = _CreateServices();
        services.AddKeyedSingleton<ICache>("redis-limits", remote);
        services.AddKeyedAttemptLimiter("shared", options => _Configure(options, "redis-limits"));
        await using var provider = services.BuildServiceProvider();
        await _StartAsync(provider);

        // when
        var result = await provider
            .GetRequiredKeyedService<IAttemptLimiter>("shared")
            .AcquireAsync("sign-in", _Subject, new AttemptQuota(2, TimeSpan.FromMinutes(1)), AbortToken);

        // then
        result.Count.Should().Be(1);
        await remote
            .Received(1)
            .IncrementAsync(result.ResetToken!, 1L, Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_closed_and_keep_lockouts_when_the_counter_cache_is_full()
    {
        // given - two locked-out subjects fill the cache
        await using var provider = _Build(maxItems: 2);
        await _StartAsync(provider);
        var limiter = provider.GetRequiredKeyedService<IAttemptLimiter>(_Security);

        foreach (var subject in (string[])["locked-1", "locked-2"])
        {
            await limiter.AcquireAsync("sign-in", subject, _Quota, AbortToken);
            await limiter.AcquireAsync("sign-in", subject, _Quota, AbortToken);
        }

        // when - a caller sprays subjects to push the lockouts out
        for (var i = 0; i < 50; i++)
        {
            var subject = $"spray-{i}";
            var spray = async () => await limiter.AcquireAsync("sign-in", subject, _Quota, AbortToken);
            (await spray.Should().ThrowAsync<AttemptLimiterUnavailableException>())
                .Which.InnerException.Should()
                .BeOfType<CacheCapacityExceededException>();
        }

        // then - the lockouts hold and still charge, and a reset frees a slot
        var refused = await limiter.AcquireAsync("sign-in", "locked-1", _Quota, AbortToken);
        refused.IsAllowed.Should().BeFalse();
        refused.Count.Should().Be(3);
        (await limiter.ResetAsync("sign-in", "locked-2", _Quota, AbortToken)).Should().BeTrue();
        (await limiter.AcquireAsync("sign-in", "new", _Quota, AbortToken)).IsAllowed.Should().BeTrue();
    }

    [Fact]
    public async Task should_fail_closed_on_a_fixed_window_when_the_counter_cache_is_full()
    {
        // given - a fixed window charges through an increment rather than a compare-and-swap
        var quota = new AttemptQuota(2, TimeSpan.FromHours(1));
        await using var provider = _Build(maxItems: 1);
        var limiter = provider.GetRequiredKeyedService<IAttemptLimiter>(_Security);
        await limiter.AcquireAsync("sign-in", "first", quota, AbortToken);

        // when
        var act = async () => await limiter.AcquireAsync("sign-in", "second", quota, AbortToken);

        // then
        await act.Should().ThrowAsync<AttemptLimiterUnavailableException>();
        (await limiter.AcquireAsync("sign-in", "first", quota, AbortToken)).Count.Should().Be(2);
    }

    [Fact]
    public async Task should_fail_startup_when_a_keyed_limiter_names_a_missing_cache()
    {
        // given
        await using var provider = _Build(cacheName: "missing");

        // when
        var act = () => _StartAsync(provider);

        // then
        (await act.Should().ThrowAsync<MissingRequiredServiceException>()).WithMessage(
            "*attempt limiter cache 'missing' is not registered*attempt limiter 'security'*setup.AddNamed(\"missing\", ...)*"
        );
    }

    [Fact]
    public async Task should_fail_startup_when_a_keyed_limiter_names_a_multi_tier_cache()
    {
        // given - a cache that is neither tier, the shape a named hybrid instance registers
        var services = _CreateServices();
        services.AddKeyedSingleton("hybrid", Substitute.For<ICache>());
        services.AddKeyedAttemptLimiter(_Security, options => _Configure(options, "hybrid"));
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'hybrid'*single-tier*");
    }

    [Fact]
    public async Task should_check_every_keyed_limiter_at_startup()
    {
        // given - the first limiter is sound, the second is not
        var services = _CreateServices();
        services.AddKeyedAttemptLimiter(_Security, options => _Configure(options, _SecurityCache));
        services.AddKeyedAttemptLimiter("reveals", options => _Configure(options, "missing"));
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().ThrowAsync<MissingRequiredServiceException>().WithMessage("*'reveals'*");
    }

    [Fact]
    public async Task should_report_one_failure_when_a_limiter_is_configured_twice()
    {
        // given - the second call adjusts the first one's options
        var services = _CreateServices();
        services.AddKeyedAttemptLimiter(_Security, options => _Configure(options, _SecurityCache));
        services.AddKeyedAttemptLimiter(_Security, static options => options.CacheName = "missing");
        await using var provider = services.BuildServiceProvider();

        // when
        var exception = await Record.ExceptionAsync(() => _StartAsync(provider));

        // then - ThrowAsync would look inside the StartupValidationException that two failures raise
        exception.Should().BeOfType<MissingRequiredServiceException>().Which.Message.Should().Contain("'missing'");
    }

    [Fact]
    public async Task should_report_invalid_keyed_options_together_with_other_failed_checks()
    {
        // given - the default limiter registers the runner first, so it runs before the options' own startup check
        var services = _CreateServices();
        services.AddKeyedAttemptLimiter(_Security, static options => options.CacheName = _SecurityCache);
        services.AddKeyedAttemptLimiter("reveals", options => _Configure(options, "missing"));
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        var failures = (await act.Should().ThrowAsync<StartupValidationException>()).Which.InnerExceptions;
        failures.Should().HaveCount(2);
        failures.Should().ContainSingle(static x => x is OptionsValidationException);
        failures.Should().ContainSingle(static x => x is MissingRequiredServiceException);
    }

    [Fact]
    public async Task should_fail_startup_when_a_keyed_limiter_needs_a_default_cache_and_none_exists()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedAttemptLimiter(_Security, static options => options.SubjectKey = _SubjectKey);
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should()
            .ThrowAsync<MissingRequiredServiceException>()
            .WithMessage("*ICache is not registered*'security'*");
    }

    [Fact]
    public async Task should_validate_keyed_options_by_name()
    {
        // given - the default limiter's valid options must not mask the keyed limiter's invalid ones
        var services = _CreateServices();
        services.AddKeyedAttemptLimiter(_Security, options => options.CacheName = _SecurityCache);
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => _StartAsync(provider);

        // then
        await act.Should().ThrowAsync<OptionsValidationException>().WithMessage("*SubjectKey*");
        provider.GetRequiredService<IAttemptLimiter>().Should().NotBeNull();
    }

    [Fact]
    public async Task should_give_each_keyed_limiter_its_own_fingerprint_key_prefix_and_purposes()
    {
        // given
        var services = _CreateServices();
        services.AddKeyedAttemptLimiter(_Security, (options, _) =>
        {
            options.SubjectKey = _OtherSubjectKey;
            options.KeyPrefix = "security";
            options.CacheName = _SecurityCache;
            options.Purposes["mfa"] = _Quota;
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var store = provider.GetRequiredKeyedService<IAttemptLimiterStore>(_Security);
        var fingerprinter = provider.GetRequiredKeyedService<AttemptSubjectFingerprinter>(_Security);
        var purposes = provider.GetRequiredKeyedService<IAttemptPurposeCatalog>(_Security).GetPurposes();

        // then
        store.KeyPrefix.Should().Be("security");
        store.Fingerprinter.Should().BeSameAs(fingerprinter);
        fingerprinter
            .Compute("mfa", _Subject)
            .Should()
            .NotBe(provider.GetRequiredService<AttemptSubjectFingerprinter>().Compute("mfa", _Subject));
        purposes.Should().ContainSingle().Which.Key.Should().Be("mfa");
        provider.GetRequiredService<IAttemptPurposeCatalog>().GetPurposes().Should().BeEmpty();
    }

    [Fact]
    public async Task should_register_no_default_limiter_for_a_keyed_one()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(static setup => setup.UseInMemory());
        services.AddKeyedAttemptLimiter(_Security, options => options.SubjectKey = _SubjectKey);
        await using var provider = services.BuildServiceProvider();

        // when
        await _StartAsync(provider);

        // then
        provider.GetService<IAttemptLimiter>().Should().BeNull();
        provider.GetKeyedService<IAttemptLimiter>("other").Should().BeNull();
        provider.GetRequiredKeyedService<IAttemptLimiter>(_Security).Should().NotBeNull();
    }

    [Fact]
    public async Task should_keep_a_keyed_limiter_the_application_registers()
    {
        // given
        var custom = Substitute.For<IAttemptLimiter>();
        var services = _CreateServices();
        services.AddKeyedSingleton(_Security, custom);
        services.AddKeyedAttemptLimiter(_Security, options => _Configure(options, _SecurityCache));
        await using var provider = services.BuildServiceProvider();

        // when
        var resolved = provider.GetRequiredKeyedService<IAttemptLimiter>(_Security);

        // then
        resolved.Should().BeSameAs(custom);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_bind_a_keyed_limiter_from_configuration_without_inheriting_the_default_section(
        bool useCanonicalSection
    )
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:RateLimiting:SubjectKey"] = _SubjectKey,
                    ["Headless:RateLimiting:KeyPrefix"] = "edge",
                    ["Headless:RateLimiting:security:SubjectKey"] = _OtherSubjectKey,
                    ["Headless:RateLimiting:security:CacheName"] = _SecurityCache,
                }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        _AddCaching(services, maxItems: 10);
        services.AddAttemptLimiter();

        if (useCanonicalSection)
        {
            services.AddKeyedAttemptLimiter(_Security);
        }
        else
        {
            services.AddKeyedAttemptLimiter(_Security, configuration.GetSection("Headless:RateLimiting:security"));
        }

        await using var provider = services.BuildServiceProvider();

        // when
        await _StartAsync(provider);
        var options = provider.GetRequiredService<IOptionsMonitor<AttemptLimiterOptions>>().Get(_Security);

        // then
        options.SubjectKey.Should().Be(_OtherSubjectKey);
        options.CacheName.Should().Be(_SecurityCache);
        options.KeyPrefix.Should().Be("attempts");
        provider.GetRequiredService<IAttemptLimiterStore>().KeyPrefix.Should().Be("edge");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void should_refuse_a_blank_limiter_name(string name)
    {
        var act = () => new ServiceCollection().AddKeyedAttemptLimiter(name, static _ => { });

        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    private static ServiceProvider _Build(string cacheName = _SecurityCache, int maxItems = 100)
    {
        var services = _CreateServices(maxItems);
        services.AddKeyedAttemptLimiter(_Security, options => _Configure(options, cacheName));

        return services.BuildServiceProvider();
    }

    private static ServiceCollection _CreateServices(int maxItems = 100)
    {
        var services = new ServiceCollection();
        _AddCaching(services, maxItems);
        services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);

        return services;
    }

    private static void _AddCaching(ServiceCollection services, int maxItems)
    {
        services.AddLogging();
        services.AddHeadlessCaching(setup =>
        {
            setup.UseInMemory();
            setup.AddNamed(_SecurityCache, instance =>
                instance.UseInMemory(options =>
                {
                    options.MaxItems = maxItems;
                    options.CapacityPolicy = InMemoryCacheCapacityPolicy.RejectNewEntries;
                })
            );
        });
    }

    private static void _Configure(AttemptLimiterOptions options, string cacheName)
    {
        options.SubjectKey = _SubjectKey;
        options.CacheName = cacheName;
    }

    private static async Task _StartAsync(IServiceProvider provider)
    {
        foreach (var service in provider.GetServices<IHostedService>().OfType<IHostedLifecycleService>())
        {
            await service.StartingAsync(AbortToken);
        }
    }
}
