// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;

namespace Tests.CanonicalUrls;

public sealed class CanonicalUrlEndpointConventionBuilderExtensionsTests : TestBase
{
    [Theory]
    [InlineData("/plain?State=AbC", "/plain/?state=abc")]
    [InlineData("/files/robots.txt?State=AbC", "/files/robots.txt?state=abc")]
    [InlineData("/callback?State=AbC", "/callback/?State=AbC")]
    public async Task should_apply_only_the_canonical_rules_the_endpoint_keeps(string url, string location)
    {
        // given
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.UseRouting();
        app.UseRedirectToCanonicalUrl(appendTrailingSlash: true, lowercaseUrls: true);
        app.MapGet("/plain", () => "plain");
        app.MapGroup("/files").NoTrailingSlash().MapGet("/robots.txt", () => "robots");
        app.MapGet("/callback", () => "callback").NoLowercaseQueryString();
        await app.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        // when
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative), AbortToken);

        // then
        response.Headers.Location!.PathAndQuery.Should().Be(location);
    }
}
