// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// Starts a host whose <c>DefaultEntryOptions</c> comes from configuration, where the binder does not enforce the
/// <see langword="required"/> <c>Duration</c>.
/// </summary>
public sealed class HybridCacheDefaultEntryOptionsTests : TestBase
{
    private const string _InstanceName = "orders";
    private const string _DefaultSection = "Headless:Caching:Hybrid";
    private const string _NamedSection = _DefaultSection + ":" + _InstanceName;

    [Theory]
    [InlineData(_DefaultSection, null)]
    [InlineData(_DefaultSection, "00:00:00")]
    [InlineData(_DefaultSection, "-00:00:01")]
    [InlineData(_NamedSection, null)]
    [InlineData(_NamedSection, "00:00:00")]
    [InlineData(_NamedSection, "-00:00:01")]
    public async Task should_stop_the_host_when_the_configured_default_entry_has_no_positive_duration(
        string section,
        string? duration
    )
    {
        // given
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [$"{section}:DefaultEntryOptions:IsFailSafeEnabled"] = "true",
        };

        if (duration is not null)
        {
            settings[$"{section}:DefaultEntryOptions:Duration"] = duration;
        }

        using var host = _CreateHost(settings);

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>())
            .Which.Failures.Should()
            .ContainSingle()
            .Which.Should()
            .Contain($"{section}:DefaultEntryOptions:Duration");
    }

    [Fact]
    public async Task should_apply_the_configured_default_entry_to_a_call_without_options()
    {
        // given - both durations stay under the 5-minute DefaultLocalExpiration, which caps what the memory tier reports
        using var host = _CreateHost(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [$"{_DefaultSection}:DefaultEntryOptions:Duration"] = "00:04:00",
                [$"{_NamedSection}:DefaultEntryOptions:Duration"] = "00:03:00",
            }
        );
        await host.StartAsync(AbortToken);
        var defaultCache = host.Services.GetRequiredService<ICache>();
        var namedCache = host.Services.GetRequiredService<ICacheProvider>().GetCache(_InstanceName);

        // when - both caches share the tiers, so each writes its own key
        await defaultCache.GetOrAddAsync<string>("key", _ => ValueTask.FromResult<string?>("default"), AbortToken);
        await namedCache.GetOrAddAsync<string>("named-key", _ => ValueTask.FromResult<string?>("named"), AbortToken);

        // then
        (await defaultCache.GetAsync<string>("key", AbortToken)).Value.Should().Be("default");
        (await defaultCache.GetExpirationAsync("key", AbortToken)).Should().Be(TimeSpan.FromMinutes(4));
        (await namedCache.GetAsync<string>("named-key", AbortToken)).Value.Should().Be("named");
        (await namedCache.GetExpirationAsync("named-key", AbortToken)).Should().Be(TimeSpan.FromMinutes(3));

        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_start_when_no_default_entry_is_configured()
    {
        // given
        using var host = _CreateHost([]);

        // when
        await host.StartAsync(AbortToken);

        // then
        host.Services.GetRequiredService<ICache>().DefaultEntryOptions.Should().BeNull();
        host.Services.GetRequiredService<ICacheProvider>()
            .GetCache(_InstanceName)
            .DefaultEntryOptions.Should()
            .BeNull();

        await host.StopAsync(AbortToken);
    }

    private static IHost _CreateHost(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(settings);
        var timeProvider = new FakeTimeProvider();
        builder.Services.AddSingleton<TimeProvider>(timeProvider);
        builder.Services.AddHeadlessCaching(setup =>
        {
            setup.AddMemoryTier();
            setup.RegisterTierProvider(CacheConstants.RemoteCacheProvider, services =>
                services.AddSingleton<IRemoteCache>(_ => new InMemoryRemoteCacheAdapter(
                    new InMemoryCache(timeProvider, new InMemoryCacheOptions())
                ))
            );
            setup.UseHybrid();
            setup.AddNamed(_InstanceName, static instance => instance.UseHybrid());
            setup.UseSingleInstanceBackplane();
        });

        return builder.Build();
    }
}
