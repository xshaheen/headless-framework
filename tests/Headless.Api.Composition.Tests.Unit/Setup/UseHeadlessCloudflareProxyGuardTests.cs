// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;

namespace Tests.Setup;

public sealed class UseHeadlessCloudflareProxyGuardTests : TestBase
{
    [Fact]
    public async Task should_refuse_forwarded_headers_after_the_cloudflare_proxy_step()
    {
        // given
        await using var app = _Build();
        var properties = ((IApplicationBuilder)app).Properties;
        properties[HeadlessApiPipelineKeys.CloudflareProxyApplied] = true;

        // when
        var withForwardedHeaders = () => app.UseHeadless();

        // then
        withForwardedHeaders
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*UseCloudflareProxy()*UseForwardedHeaders = false*");
        properties.Should().NotContainKey(HeadlessApiPipelineKeys.DefaultsApplied);
    }

    [Fact]
    public async Task should_run_after_the_cloudflare_proxy_step_when_forwarded_headers_are_off()
    {
        // given
        await using var app = _Build();
        var properties = ((IApplicationBuilder)app).Properties;
        properties[HeadlessApiPipelineKeys.CloudflareProxyApplied] = true;

        // when
        var withoutForwardedHeaders = () => app.UseHeadless(options => options.UseForwardedHeaders = false);

        // then
        withoutForwardedHeaders.Should().NotThrow();
        properties[HeadlessApiPipelineKeys.DefaultsApplied].Should().Be(true);
    }

    [Fact]
    public async Task should_keep_forwarded_headers_without_the_cloudflare_proxy_step()
    {
        // given
        await using var app = _Build();

        // when
        var withForwardedHeaders = () => app.UseHeadless();

        // then
        withForwardedHeaders.Should().NotThrow();
        ((IApplicationBuilder)app).Properties[HeadlessApiPipelineKeys.DefaultsApplied].Should().Be(true);
    }

    private static WebApplication _Build()
    {
        var builder = WebApplication.CreateBuilder();
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenApi.Enabled = false;
            options.OpenTelemetry.Enabled = false;
        });

        return builder.Build();
    }
}
