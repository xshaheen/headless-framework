// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Cloudflare;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

public sealed class CloudflareIpRangeProviderTests : CloudflareTestBase
{
    private const string _PublishedBody = """
        {
          "result": {
            "ipv4_cidrs": ["104.16.0.0/13", "172.64.0.0/13"],
            "ipv6_cidrs": ["2606:4700::/32"],
            "jdcloud_cidrs": ["116.196.89.192/27", "2402:db40:5100:1011::/64"],
            "etag": "38f79d050aa027e3be3865e495dcc9bc"
          },
          "success": true,
          "errors": [],
          "messages": []
        }
        """;

    [Fact]
    public void should_compile_in_cloudflares_published_ranges()
    {
        // given
        var provider = BuildProvider(setup => setup.UseIpRanges()).GetRequiredService<ICloudflareIpRangeProvider>();

        // when
        var ranges = provider.Current;

        // then
        ranges.IPv4Networks.Should().HaveCount(15);
        ranges.IPv6Networks.Should().HaveCount(7);
        ranges.RefreshedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("104.16.0.1", true)]
    [InlineData("173.245.48.5", true)]
    [InlineData("131.0.75.255", true)]
    [InlineData("2606:4700::6810:1", true)]
    [InlineData("2c0f:f248::1", true)]
    [InlineData("::ffff:104.16.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("10.0.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("2001:4860::8888", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("::1", false)]
    [InlineData("::8.8.8.8", false)]
    [InlineData("::", false)]
    public void should_tell_whether_an_address_is_a_cloudflare_edge(string address, bool expected)
    {
        // given
        var provider = BuildProvider(setup => setup.UseIpRanges()).GetRequiredService<ICloudflareIpRangeProvider>();

        // when
        var isCloudflare = provider.IsCloudflareIp(IPAddress.Parse(address));

        // then
        isCloudflare.Should().Be(expected);
    }

    [Fact]
    public void should_reject_a_null_address()
    {
        // given
        var provider = BuildProvider(setup => setup.UseIpRanges()).GetRequiredService<ICloudflareIpRangeProvider>();

        // when
        var act = () => provider.IsCloudflareIp(null!);

        // then
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_accept_the_compiled_in_ranges_as_a_refresh()
    {
        // given
        var builtIn = new CloudflareIpsEnvelope
        {
            Success = true,
            Result = new CloudflareIpsResult
            {
                Ipv4Cidrs = [.. CloudflareBuiltInIpRanges.IPv4],
                Ipv6Cidrs = [.. CloudflareBuiltInIpRanges.IPv6],
            },
        };

        // when
        var accepted = CloudflareIpRangeRefreshService.TryCreateRanges(
            builtIn,
            includeJdCloudRanges: false,
            Clock.GetUtcNow(),
            out var ranges,
            out var reason
        );

        // then
        accepted.Should().BeTrue(reason);
        ranges!.IPv4Networks.Should().HaveCount(15);
        ranges.IPv6Networks.Should().HaveCount(7);
    }

    [Fact]
    public async Task should_replace_the_ranges_with_the_published_list()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, _PublishedBody);
        var services = BuildProvider(setup => setup.UseIpRanges(), handler);
        var provider = services.GetRequiredService<ICloudflareIpRangeProvider>();

        // when
        var refreshed = await _Service(services).RefreshOnceAsync(AbortToken);

        // then
        refreshed.Should().BeTrue();
        handler
            .Requests.Should()
            .ContainSingle()
            .Which.RequestUri!.ToString()
            .Should()
            .Be("https://api.cloudflare.com/client/v4/ips");
        provider
            .Current.IPv4Networks.Should()
            .Equal(IPNetwork.Parse("104.16.0.0/13"), IPNetwork.Parse("172.64.0.0/13"));
        provider.Current.IPv6Networks.Should().Equal(IPNetwork.Parse("2606:4700::/32"));
        provider.Current.RefreshedAt.Should().Be(Clock.GetUtcNow());
        provider.IsCloudflareIp(IPAddress.Parse("116.196.89.200")).Should().BeFalse();
    }

    [Fact]
    public async Task should_ask_for_and_add_the_jd_cloud_ranges_when_they_are_included()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, _PublishedBody);
        var services = BuildProvider(setup => setup.UseIpRanges(o => o.IncludeJdCloudRanges = true), handler);
        var provider = services.GetRequiredService<ICloudflareIpRangeProvider>();

        // when
        var refreshed = await _Service(services).RefreshOnceAsync(AbortToken);

        // then
        refreshed.Should().BeTrue();
        handler
            .Requests.Single()
            .RequestUri!.ToString()
            .Should()
            .Be("https://api.cloudflare.com/client/v4/ips?networks=jdcloud");
        provider.Current.IPv4Networks.Should().HaveCount(3);
        provider.Current.IPv6Networks.Should().HaveCount(2);
        provider.IsCloudflareIp(IPAddress.Parse("116.196.89.200")).Should().BeTrue();
        provider.IsCloudflareIp(IPAddress.Parse("2402:db40:5100:1011::1")).Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_the_api_version_segment_of_a_base_url_without_a_trailing_slash()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, _PublishedBody);
        var services = BuildProvider(
            setup => setup.UseIpRanges(o => o.ApiBaseUrl = "http://127.0.0.1:8787/client/v4"),
            handler
        );

        // when
        await _Service(services).RefreshOnceAsync(AbortToken);

        // then
        handler.Requests.Single().RequestUri!.ToString().Should().Be("http://127.0.0.1:8787/client/v4/ips");
    }

    [Theory]
    [InlineData("""{"success":false,"result":null}""")]
    [InlineData("""{"success":true,"result":null}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":[],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":[]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["not-a-network"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.1/13"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["2606:4700::/32"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["104.16.0.0/13"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["0.0.0.0/0"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["96.0.0.0/7"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["2600::/15"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["10.1.0.0/16"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["192.168.0.0/24"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["127.0.0.0/8"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["203.0.113.0/24"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["224.0.0.0/8"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["::ffff:0:0/96"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["::ffff:6810:0/112"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["2001:db8::/48"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["fd00::/16"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["fe80::/64"]}}""")]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["ff02::/16"]}}""")]
    public async Task should_keep_the_current_ranges_when_the_published_list_fails_a_check(string body)
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, body);
        var services = BuildProvider(setup => setup.UseIpRanges(), handler);
        var provider = services.GetRequiredService<ICloudflareIpRangeProvider>();
        var before = provider.Current;

        // when
        var refreshed = await _Service(services).RefreshOnceAsync(AbortToken);

        // then
        refreshed.Should().BeFalse();
        provider.Current.Should().BeSameAs(before);
    }

    [Fact]
    public async Task should_reject_a_jd_cloud_entry_in_a_reserved_range()
    {
        // given
        const string body = """
            {"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["2606:4700::/32"],"jdcloud_cidrs":["10.0.0.0/24"]}}
            """;
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, body);
        var services = BuildProvider(setup => setup.UseIpRanges(o => o.IncludeJdCloudRanges = true), handler);

        // when
        var refreshed = await _Service(services).RefreshOnceAsync(AbortToken);

        // then
        refreshed.Should().BeFalse();
        services.GetRequiredService<ICloudflareIpRangeProvider>().Current.RefreshedAt.Should().BeNull();
    }

    [Theory]
    [InlineData("""{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["2606:4700::/32"]}}""")]
    [InlineData(
        """{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["2606:4700::/32"],"jdcloud_cidrs":null}}"""
    )]
    [InlineData(
        """{"success":true,"result":{"ipv4_cidrs":["104.16.0.0/13"],"ipv6_cidrs":["2606:4700::/32"],"jdcloud_cidrs":[]}}"""
    )]
    public async Task should_keep_previous_jd_cloud_ranges_when_refresh_omits_or_empties_jd_cloud_cidrs(string body)
    {
        // given
        using var handler = StubHttpMessageHandler.FromSequence(
            Json(HttpStatusCode.OK, _PublishedBody),
            Json(HttpStatusCode.OK, body)
        );
        var services = BuildProvider(setup => setup.UseIpRanges(o => o.IncludeJdCloudRanges = true), handler);
        var provider = services.GetRequiredService<ICloudflareIpRangeProvider>();
        var service = _Service(services);

        (await service.RefreshOnceAsync(AbortToken)).Should().BeTrue();
        var loaded = provider.Current;

        // when
        var secondRefreshed = await service.RefreshOnceAsync(AbortToken);

        // then
        secondRefreshed.Should().BeFalse();
        provider.Current.Should().BeSameAs(loaded);
        provider.IsCloudflareIp(IPAddress.Parse("116.196.89.200")).Should().BeTrue();
        provider.IsCloudflareIp(IPAddress.Parse("2402:db40:5100:1011::1")).Should().BeTrue();
    }

    [Fact]
    public void should_reject_a_list_with_more_networks_than_the_cap()
    {
        // given
        var ipv4 = Enumerable
            .Range(0, CloudflareIpRangeRefreshService.MaxNetworkCount)
            .Select(i => $"104.{16 + (i / 256)}.{i % 256}.0/24")
            .ToList();
        var envelope = new CloudflareIpsEnvelope
        {
            Success = true,
            Result = new CloudflareIpsResult { Ipv4Cidrs = ipv4, Ipv6Cidrs = ["2606:4700::/32"] },
        };

        // when
        var accepted = CloudflareIpRangeRefreshService.TryCreateRanges(
            envelope,
            includeJdCloudRanges: false,
            Clock.GetUtcNow(),
            out var ranges,
            out var reason
        );

        // then
        accepted.Should().BeFalse();
        ranges.Should().BeNull();
        reason.Should().Contain(CloudflareIpRangeRefreshService.MaxNetworkCount.ToString(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, SuccessBody)]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>")]
    public async Task should_keep_the_current_ranges_when_the_fetch_fails(HttpStatusCode status, string body)
    {
        // given
        using var handler = new StubHttpMessageHandler(status, body);
        var services = BuildProvider(setup => setup.UseIpRanges(), handler);
        var provider = services.GetRequiredService<ICloudflareIpRangeProvider>();
        var before = provider.Current;

        // when
        var refreshed = await _Service(services).RefreshOnceAsync(AbortToken);

        // then
        refreshed.Should().BeFalse();
        provider.Current.Should().BeSameAs(before);
    }

    [Fact]
    public async Task should_not_fetch_when_the_background_refresh_is_off()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, _PublishedBody);
        var service = _Service(BuildProvider(setup => setup.UseIpRanges(), handler));

        // when
        await service.StartAsync(AbortToken);
        await service.ExecuteTask!;
        await service.StopAsync(AbortToken);

        // then
        handler.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_refresh_at_start_and_again_after_each_interval()
    {
        // given
        using var handler = new StubHttpMessageHandler(HttpStatusCode.OK, _PublishedBody);
        var interval = TimeSpan.FromHours(6);
        var service = _Service(
            BuildProvider(
                setup =>
                    setup.UseIpRanges(o =>
                    {
                        o.EnableBackgroundRefresh = true;
                        o.RefreshInterval = interval;
                    }),
                handler
            )
        );

        // when
        await service.StartAsync(AbortToken);
        await Clock.WhenTimerCreated(interval).Bounded();
        var afterStart = handler.CallCount;
        var nextWait = Clock.WatchForTimer(interval);
        Clock.Advance(interval);
        await nextWait.Bounded();
        await service.StopAsync(AbortToken);

        // then
        afterStart.Should().Be(1);
        handler.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task should_retry_after_the_retry_delay_when_a_refresh_fails()
    {
        // given
        using var handler = StubHttpMessageHandler.FromSequence(
            Json(HttpStatusCode.Forbidden, SuccessBody),
            Json(HttpStatusCode.OK, _PublishedBody)
        );
        var retryDelay = TimeSpan.FromMinutes(3);
        var services = BuildProvider(
            setup =>
                setup.UseIpRanges(o =>
                {
                    o.EnableBackgroundRefresh = true;
                    o.RetryDelay = retryDelay;
                }),
            handler
        );
        var service = _Service(services);

        // when
        await service.StartAsync(AbortToken);
        await Clock.WhenTimerCreated(retryDelay).Bounded();
        var nextWait = Clock.WatchForTimer(TimeSpan.FromHours(24));
        Clock.Advance(retryDelay);
        await nextWait.Bounded();
        await service.StopAsync(AbortToken);

        // then
        handler.CallCount.Should().Be(2);
        services.GetRequiredService<ICloudflareIpRangeProvider>().Current.RefreshedAt.Should().NotBeNull();
    }

    private static CloudflareIpRangeRefreshService _Service(IServiceProvider services) =>
        services.GetServices<IHostedService>().OfType<CloudflareIpRangeRefreshService>().Single();
}
