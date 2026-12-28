// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Cloudflare;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Enrichment;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class CloudflareProxySetupTests : TestBase
{
    [Fact]
    public void should_register_the_compiled_in_ip_ranges_when_the_app_does_not_call_use_ip_ranges()
    {
        using var provider = _Build(cloudflare => cloudflare.UseCloudflareProxy());

        provider.GetService<ICloudflareIpRangeProvider>().Should().NotBeNull();
        provider
            .GetRequiredService<IOptions<CloudflareIpRangeOptions>>()
            .Value.EnableBackgroundRefresh.Should()
            .BeFalse();
        provider
            .GetRequiredService<IOptions<CloudflareProxyOptions>>()
            .Value.RejectUnverifiedRequests.Should()
            .BeFalse();
        provider.GetServices<ILogEnricher>().OfType<CloudflareLogEnricher>().Should().ContainSingle();
    }

    [Fact]
    public void should_keep_the_app_ip_range_options_whether_use_ip_ranges_comes_before_or_after_the_proxy()
    {
        using var before = _Build(cloudflare =>
            cloudflare.UseIpRanges(options => options.EnableBackgroundRefresh = true).UseCloudflareProxy()
        );
        using var after = _Build(cloudflare =>
            cloudflare.UseCloudflareProxy().UseIpRanges(options => options.EnableBackgroundRefresh = true)
        );

        before.GetRequiredService<IOptions<CloudflareIpRangeOptions>>().Value.EnableBackgroundRefresh.Should().BeTrue();
        after.GetRequiredService<IOptions<CloudflareIpRangeOptions>>().Value.EnableBackgroundRefresh.Should().BeTrue();
    }

    [Fact]
    public void should_refuse_a_second_proxy_registration()
    {
        var register = () =>
            new ServiceCollection().AddHeadlessCloudflare(cloudflare =>
                cloudflare.UseCloudflareProxy().UseCloudflareProxy()
            );

        register.Should().Throw<InvalidOperationException>().WithMessage("*already registered*");
    }

    [Fact]
    public void should_bind_options_from_configuration_and_from_either_delegate()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["RejectUnverifiedRequests"] = "true",
                    ["BypassNetworks:0"] = "10.0.0.0/8",
                }
            )
            .Build();

        using var bound = _Build(cloudflare => cloudflare.UseCloudflareProxy(configuration));
        using var direct = _Build(cloudflare =>
            cloudflare.UseCloudflareProxy(options => options.TrustLoopbackProxy = true)
        );
        using var withServices = _Build(cloudflare =>
            cloudflare.UseCloudflareProxy((options, services) => options.TrustLoopbackProxy = services is not null)
        );

        var boundOptions = bound.GetRequiredService<IOptions<CloudflareProxyOptions>>().Value;
        boundOptions.RejectUnverifiedRequests.Should().BeTrue();
        boundOptions.BypassNetworks.Should().Equal("10.0.0.0/8");
        direct.GetRequiredService<IOptions<CloudflareProxyOptions>>().Value.TrustLoopbackProxy.Should().BeTrue();
        withServices.GetRequiredService<IOptions<CloudflareProxyOptions>>().Value.TrustLoopbackProxy.Should().BeTrue();
    }

    [Fact]
    public void should_reject_invalid_options_when_they_are_read()
    {
        using var provider = _Build(cloudflare =>
            cloudflare.UseCloudflareProxy(options => options.BypassNetworks = ["0.0.0.0/0"])
        );

        var read = () => provider.GetRequiredService<IOptions<CloudflareProxyOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().WithMessage("*matches every address*");
    }

    [Fact]
    public async Task should_add_the_middleware_once_when_called_twice()
    {
        await using var app = _App(registerProxy: true, rejectUnverified: true);
        var pipeline = (IApplicationBuilder)app;

        app.UseCloudflareProxy();
        var second = () => app.UseCloudflareProxy();
        second.Should().NotThrow();
        app.Run(static _ => Task.CompletedTask);
        await app.StartAsync(AbortToken);

        var verified = await app.SendAsync(
            CloudflareProxyTestHost.EdgeIpv4,
            request => request.Headers[CloudflareHeaders.ConnectingIp] = "203.0.113.7",
            cancellationToken: AbortToken
        );

        // A second middleware would see the visitor address as its peer and reject the request under Origin Lock.
        verified.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        verified.GetCloudflareRequest()!.IsFromCloudflare.Should().BeTrue();
        verified.Connection.RemoteIpAddress!.ToString().Should().Be("203.0.113.7");
        pipeline.Properties.Should().ContainKey(HeadlessApiPipelineKeys.CloudflareProxyApplied);
    }

    [Fact]
    public async Task should_refuse_to_run_after_use_headless()
    {
        await using var app = _App(registerProxy: true);
        ((IApplicationBuilder)app).Properties[HeadlessApiPipelineKeys.DefaultsApplied] = true;

        var use = () => app.UseCloudflareProxy();

        use.Should().Throw<InvalidOperationException>().WithMessage("*must run before app.UseHeadless()*");
    }

    [Fact]
    public async Task should_refuse_to_run_when_the_proxy_is_not_registered()
    {
        await using var app = _App(registerProxy: false);

        var use = () => app.UseCloudflareProxy();

        use.Should().Throw<InvalidOperationException>().WithMessage("*not registered*");
        ((IApplicationBuilder)app).Properties.Should().NotContainKey(HeadlessApiPipelineKeys.CloudflareProxyApplied);
    }

    [Theory]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED")]
    [InlineData("ForwardedHeaders_Enabled")]
    public async Task should_refuse_startup_when_aspnetcore_forwarded_headers_is_enabled_without_origin_secrets(
        string configKey
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [configKey] = "true" });
        builder.Services.AddHeadlessCloudflare(cloudflare => cloudflare.UseCloudflareProxy());

        await using var app = builder.Build();
        app.UseCloudflareProxy();
        app.Run(static _ => Task.CompletedTask);

        var start = () => app.StartAsync(AbortToken);

        await start
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*ASPNETCORE_FORWARDEDHEADERS_ENABLED*");
    }

    [Theory]
    [InlineData("ASPNETCORE_FORWARDEDHEADERS_ENABLED")]
    [InlineData("ForwardedHeaders_Enabled")]
    public async Task should_allow_aspnetcore_forwarded_headers_when_origin_secrets_are_configured(string configKey)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [configKey] = "true" });
        builder.Services.AddHeadlessCloudflare(cloudflare =>
            cloudflare.UseCloudflareProxy(options =>
            {
                options.OriginSecretHeader = "X-Origin-Secret";
                options.OriginSecrets = [new('s', 32)];
            })
        );

        await using var app = builder.Build();
        app.UseCloudflareProxy();
        app.Run(static _ => Task.CompletedTask);

        await app.StartAsync(AbortToken);
    }

    private static ServiceProvider _Build(Action<HeadlessCloudflareSetupBuilder> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCloudflare(configure);

        return services.BuildServiceProvider();
    }

    private static WebApplication _App(bool registerProxy, bool rejectUnverified = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHeadlessCloudflare(cloudflare =>
        {
            if (registerProxy)
            {
                cloudflare.UseCloudflareProxy(options => options.RejectUnverifiedRequests = rejectUnverified);
            }
            else
            {
                cloudflare.UseIpRanges();
            }
        });

        return builder.Build();
    }
}
