// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using tusdotnet.Stores;

namespace Tests;

public sealed class TusCorsDefaultsTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_expose_tus_headers_only_on_opted_in_headless_policies_in_either_order(bool tusFirst)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        void registerTus() => services.AddHeadlessTus(tus => tus.UseStore(new TusDiskStore(Path.GetTempPath())));
        if (tusFirst)
        {
            registerTus();
        }

        services.AddHeadlessCors(options =>
        {
            options.AllowedOrigins.Add("https://example.com");
            options.ExposedHeaders.AddRange(["upload-offset", "X-Custom"]);
            options.AllowedMethods.Add("GET");
        });
        services.AddHeadlessCors(
            "private",
            options =>
            {
                options.AllowedOrigins.Add("https://example.com");
                options.ExposeFrameworkHeaders = false;
            }
        );
        services.AddCors(options => options.AddPolicy("raw", policy => policy.AllowAnyOrigin()));
        if (!tusFirst)
        {
            registerTus();
        }

        await using var provider = services.BuildServiceProvider();
        var cors = provider.GetRequiredService<IOptions<CorsOptions>>().Value;
        var policy = cors.GetPolicy(HeadlessCorsConstants.RestrictedCors)!;
        policy.Methods.Should().Equal("GET");
        policy.ExposedHeaders.Should().Contain("X-Custom");
        foreach (var header in TusCorsDefaults.ExposedHeaders)
        {
            policy
                .ExposedHeaders.Should()
                .ContainSingle(h => string.Equals(h, header, StringComparison.OrdinalIgnoreCase));
        }

        cors.GetPolicy("private")!.ExposedHeaders.Should().BeEmpty();
        cors.GetPolicy("raw")!.ExposedHeaders.Should().BeEmpty();
    }

    [Fact]
    public void should_cover_the_tus_response_surface_when_exposed_headers()
    {
        // A browser client cannot resume without reading these cross-origin
        TusCorsDefaults
            .ExposedHeaders.Should()
            .Contain([
                "Location",
                "Tus-Resumable",
                "Upload-Offset",
                "Upload-Length",
                "Upload-Defer-Length",
                "Upload-Expires",
                "Upload-Metadata",
            ]);
    }

    [Fact]
    public void should_cover_the_tus_request_surface_when_allowed_headers()
    {
        TusCorsDefaults
            .AllowedHeaders.Should()
            .Contain([
                "Tus-Resumable",
                "Upload-Length",
                "Upload-Metadata",
                "Upload-Checksum",
                "Content-Type",
                "Authorization",
            ]);
    }

    [Fact]
    public void should_include_patch_and_delete_when_allowed_methods()
    {
        // PATCH (append) and DELETE (termination) are the ones default CORS configs miss
        TusCorsDefaults.AllowedMethods.Should().Contain(["PATCH", "DELETE", "HEAD", "POST", "OPTIONS", "GET"]);
    }

    [Fact]
    public void should_apply_headers_and_methods_to_the_policy_when_with_tus_headers()
    {
        // given
        var builder = new CorsPolicyBuilder().WithOrigins("https://app.example.com");

        // when
        var policy = builder.WithTusHeaders().Build();

        // then
        policy.Headers.Should().Contain(TusCorsDefaults.AllowedHeaders);
        policy.ExposedHeaders.Should().Contain(TusCorsDefaults.ExposedHeaders);
        policy.Methods.Should().Contain(TusCorsDefaults.AllowedMethods);
        policy.Origins.Should().ContainSingle().Which.Should().Be("https://app.example.com");
    }
}
