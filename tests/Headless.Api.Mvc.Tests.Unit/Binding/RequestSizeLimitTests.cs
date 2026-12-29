// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Reflection;
using System.Text;
using Headless.Api;
using Headless.Context;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Binding;

/// <summary>Pins the request size limit of an MVC action on a server that does not enforce it itself.</summary>
public sealed class RequestSizeLimitTests : TestBase
{
    private const int _Limit = 32;
    private const string _Within = """{"name":"lamp"}""";
    private static readonly string _Over = $$"""{"name":"{{new string('a', _Limit)}}"}""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_answer_413_for_a_body_over_the_limit(bool declaresLength)
    {
        await using var app = await _StartAsync();

        using var response = await _PostAsync(app, "/sizes/limited", _Over, declaresLength);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Fact]
    public async Task should_answer_413_for_a_form_over_the_limit()
    {
        await using var app = await _StartAsync();
        using var content = new FormUrlEncodedContent([new("name", new string('a', _Limit))]);

        using var response = await app.GetTestClient().PostAsync("/sizes/form", content, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Theory]
    [InlineData("/sizes/limited", true)]
    [InlineData("/sizes/limited", false)]
    // The action's own attribute wins over its controller's.
    [InlineData("/sizes/unlimited", true)]
    [InlineData("/sizes/unlimited", false)]
    public async Task should_run_the_action_for_a_body_the_limit_allows(string url, bool declaresLength)
    {
        await using var app = await _StartAsync();
        var body = string.Equals(url, "/sizes/limited", StringComparison.Ordinal) ? _Within : _Over;

        using var response = await _PostAsync(app, url, body, declaresLength);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<HttpResponseMessage> _PostAsync(WebApplication app, string url, string json, bool declaresLength)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        // A stream that cannot seek has no length for the client to declare.
        using HttpContent content = declaresLength
            ? new ByteArrayContent(bytes)
            : new StreamContent(new Headless.IO.NonSeekableStream(new MemoryStream(bytes)));
        content.Headers.ContentType = new("application/json");

        return await app.GetTestClient().PostAsync(url, content, AbortToken);
    }

    private static async Task<WebApplication> _StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.ConfigureHeadlessMvc();
        builder.Services.AddStatusCodesRewriterMiddleware();
        builder
            .Services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                manager.ApplicationParts.Clear();
                manager.ApplicationParts.Add(new SizesPart());
            });

        var app = builder.Build();
        app.UseStatusCodesRewriter();
        app.UseExceptionHandler();
        app.MapControllers();
        await app.StartAsync(AbortToken);

        return app;
    }

    private sealed class SizesPart : ApplicationPart, IApplicationPartTypeProvider
    {
        public override string Name => nameof(RequestSizeLimitTests);

        public IEnumerable<TypeInfo> Types => [typeof(SizesController).GetTypeInfo()];
    }
}

[ApiController]
[Route("sizes")]
[RequestSizeLimit(32)]
public sealed class SizesController : ControllerBase
{
    [HttpPost("limited")]
    public string Limited(SizedBody body) => body.Name;

    [HttpPost("form")]
    public string Form([FromForm] string name) => name;

    [HttpPost("unlimited")]
    [DisableRequestSizeLimit]
    public string Unlimited(SizedBody body) => body.Name;
}

public sealed record SizedBody(string Name);
