// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Cloudflare;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class CloudflareSetupTests : CloudflareTestBase
{
    [Fact]
    public void should_register_no_ip_range_services_on_a_purge_only_host()
    {
        // given
        var services = BuildProvider(setup => setup.UseCachePurge(DefaultZone));

        // when
        var hostedServices = services.GetServices<IHostedService>();

        // then
        hostedServices.OfType<CloudflareIpRangeRefreshService>().Should().BeEmpty();
        services.GetService<ICloudflareIpRangeProvider>().Should().BeNull();
        services.GetRequiredService<ICloudflareCachePurger>().Should().NotBeNull();
    }

    [Fact]
    public void should_register_no_purge_services_on_an_ip_range_only_host()
    {
        // given
        var services = BuildProvider(setup => setup.UseIpRanges());

        // when
        var purger = services.GetService<ICloudflareCachePurger>();

        // then
        purger.Should().BeNull();
        services.GetService<ICloudflareCachePurgerProvider>().Should().BeNull();
        services
            .GetRequiredService<ICloudflareIpRangeProvider>()
            .Should()
            .BeSameAs(services.GetRequiredService<CloudflareIpRangeProvider>());
    }

    [Fact]
    public void should_refuse_a_second_call_and_an_empty_one()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessCloudflare(setup => setup.UseIpRanges());

        // when
        var second = () => services.AddHeadlessCloudflare(setup => setup.UseIpRanges());
        var empty = () => new ServiceCollection().AddHeadlessCloudflare(_ => { });

        // then
        second.Should().Throw<InvalidOperationException>().WithMessage("*already called*");
        empty.Should().Throw<InvalidOperationException>().WithMessage("*at least one feature*");
    }

    [Fact]
    public void should_refuse_a_feature_configured_twice()
    {
        // given
        var services = new ServiceCollection();

        // when
        var ipRangesTwice = () =>
            services.AddHeadlessCloudflare(setup =>
                setup.UseIpRanges().UseIpRanges(o => o.EnableBackgroundRefresh = true)
            );
        var defaultZoneTwice = () =>
            new ServiceCollection().AddHeadlessCloudflare(setup =>
                setup.UseCachePurge(DefaultZone).UseCachePurge(DefaultZone)
            );
        var zoneNameTwice = () =>
            new ServiceCollection().AddHeadlessCloudflare(setup =>
                setup.AddNamedZone("a", DefaultZone).AddNamedZone("a", DefaultZone)
            );
        var blankName = () =>
            new ServiceCollection().AddHeadlessCloudflare(setup => setup.AddNamedZone(" ", DefaultZone));

        // then
        ipRangesTwice.Should().Throw<InvalidOperationException>();
        defaultZoneTwice.Should().Throw<InvalidOperationException>().WithMessage("*AddNamedZone*");
        zoneNameTwice.Should().Throw<InvalidOperationException>().WithMessage("*'a'*");
        blankName.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_bind_every_feature_from_configuration()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["IpRanges:EnableBackgroundRefresh"] = "true",
                    ["IpRanges:RefreshInterval"] = "02:00:00",
                    ["Zone:ZoneId"] = ZoneId,
                    ["Zone:ApiToken"] = ApiToken,
                    ["Media:ZoneId"] = "9a7806061c88ada191ed06f989cc3dac",
                    ["Media:ApiToken"] = "media-token",
                }
            )
            .Build();

        // when
        var services = BuildProvider(setup =>
            setup
                .UseIpRanges(configuration.GetSection("IpRanges"))
                .UseCachePurge(configuration.GetSection("Zone"))
                .AddNamedZone("media", configuration.GetSection("Media"))
        );

        // then
        services
            .GetRequiredService<IOptions<CloudflareIpRangeOptions>>()
            .Value.RefreshInterval.Should()
            .Be(TimeSpan.FromHours(2));
        var purgeOptions = services.GetRequiredService<IOptionsMonitor<CloudflareCachePurgerOptions>>();
        purgeOptions.Get("Headless.Cloudflare.CachePurge").ZoneId.Should().Be(ZoneId);
        purgeOptions.Get("Headless.Cloudflare.CachePurge:media").ApiToken.Should().Be("media-token");
        services.GetRequiredService<ICloudflareCachePurgerProvider>().GetPurger("media").Should().NotBeNull();
    }

    [Fact]
    public void should_configure_every_feature_with_the_service_provider()
    {
        // given
        var services = BuildProvider(setup =>
            setup
                .UseIpRanges(
                    (o, sp) =>
                        o.RetryDelay =
                            sp.GetRequiredService<TimeProvider>() == Clock
                                ? TimeSpan.FromMinutes(1)
                                : TimeSpan.FromHours(1)
                )
                .UseCachePurge((o, _) => DefaultZone(o))
                .AddNamedZone("media", (o, _) => DefaultZone(o))
        );

        // when
        var ipOptions = services.GetRequiredService<IOptions<CloudflareIpRangeOptions>>().Value;

        // then
        ipOptions.RetryDelay.Should().Be(TimeSpan.FromMinutes(1));
        ipOptions.EnableBackgroundRefresh.Should().BeFalse();
        services.GetRequiredService<ICloudflareCachePurger>().Should().NotBeNull();
        services.GetRequiredService<ICloudflareCachePurgerProvider>().RegisteredNames.Should().BeEquivalentTo("media");
    }

    [Theory]
    [InlineData("")]
    [InlineData("023E105F4ECEF8AD9CA31A8372D0C353")]
    [InlineData("023e105f4ecef8ad9ca31a8372d0c35")]
    [InlineData("023e105f4ecef8ad9ca31a8372d0c3533")]
    [InlineData("023e105f4ecef8ad9ca31a8372d0c35g")]
    [InlineData("example.com")]
    public void should_reject_a_malformed_zone_id(string zoneId)
    {
        // given
        var services = BuildProvider(setup =>
            setup.UseCachePurge(o =>
            {
                DefaultZone(o);
                o.ZoneId = zoneId;
            })
        );

        // when
        var act = () =>
            services
                .GetRequiredService<IOptionsMonitor<CloudflareCachePurgerOptions>>()
                .Get("Headless.Cloudflare.CachePurge");

        // then
        act.Should().Throw<OptionsValidationException>().WithMessage("*Zone*");
    }

    [Theory]
    [InlineData("", "https://api.cloudflare.com/client/v4/")]
    [InlineData("token with space", "https://api.cloudflare.com/client/v4/")]
    [InlineData(ApiToken, "http://api.cloudflare.com/client/v4/")]
    [InlineData(ApiToken, "not a url")]
    [InlineData(ApiToken, "")]
    public void should_reject_an_invalid_token_or_base_url(string apiToken, string apiBaseUrl)
    {
        // given
        var services = BuildProvider(setup =>
            setup.AddNamedZone(
                "media",
                o =>
                {
                    DefaultZone(o);
                    o.ApiToken = apiToken;
                    o.ApiBaseUrl = apiBaseUrl;
                }
            )
        );

        // when
        var act = () =>
            services
                .GetRequiredService<IOptionsMonitor<CloudflareCachePurgerOptions>>()
                .Get("Headless.Cloudflare.CachePurge:media");

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Theory]
    [InlineData("http://api.cloudflare.com/client/v4/", 1440, 15)]
    [InlineData("", 1440, 15)]
    [InlineData("https://api.cloudflare.com/client/v4/", 0, 15)]
    [InlineData("https://api.cloudflare.com/client/v4/", 59, 15)]
    [InlineData("https://api.cloudflare.com/client/v4/", 31 * 24 * 60, 15)]
    [InlineData("https://api.cloudflare.com/client/v4/", 1440, -1)]
    [InlineData("https://api.cloudflare.com/client/v4/", 1440, 0)]
    [InlineData("https://api.cloudflare.com/client/v4/", 1440, (7 * 24 * 60) + 1)]
    public void should_reject_invalid_ip_range_options(string apiBaseUrl, int refreshMinutes, int retryMinutes)
    {
        // given
        var services = BuildProvider(setup =>
            setup.UseIpRanges(o =>
            {
                o.ApiBaseUrl = apiBaseUrl;
                o.RefreshInterval = TimeSpan.FromMinutes(refreshMinutes);
                o.RetryDelay = TimeSpan.FromMinutes(retryMinutes);
            })
        );

        // when
        var act = () => services.GetRequiredService<IOptions<CloudflareIpRangeOptions>>().Value;

        // then
        act.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void should_accept_a_loopback_http_base_url_for_a_local_stub()
    {
        // given
        var services = BuildProvider(setup =>
            setup
                .UseIpRanges(o => o.ApiBaseUrl = "http://127.0.0.1:8787/client/v4/")
                .UseCachePurge(o =>
                {
                    DefaultZone(o);
                    o.ApiBaseUrl = "http://localhost:8787/client/v4/";
                })
        );

        // when
        var ipOptions = services.GetRequiredService<IOptions<CloudflareIpRangeOptions>>().Value;
        var purgeOptions = services
            .GetRequiredService<IOptionsMonitor<CloudflareCachePurgerOptions>>()
            .Get("Headless.Cloudflare.CachePurge");

        // then
        ipOptions.ApiBaseUrl.Should().Be("http://127.0.0.1:8787/client/v4/");
        purgeOptions.ApiBaseUrl.Should().Be("http://localhost:8787/client/v4/");
    }
}
