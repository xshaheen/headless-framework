// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Api;
using Headless.Context;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Binding;

/// <summary>Pins the request size limit of a Minimal API endpoint on a server that does not enforce it itself.</summary>
public sealed class RequestSizeLimitTests : TestBase
{
    private const int _Limit = 32;
    private const string _Within = """{"name":"lamp"}""";
    private static readonly string _Over = $$"""{"name":"{{new string('a', _Limit)}}"}""";

    [Theory]
    [InlineData("/json", true)]
    [InlineData("/json", false)]
    [InlineData("/raw", true)]
    [InlineData("/raw", false)]
    [InlineData("/group/json", false)]
    [InlineData("/locked-feature", false)]
    [InlineData("/locked-unread", true)]
    [InlineData("/items/other", false)]
    [InlineData("/read-early", false)]
    public async Task should_answer_413_for_a_body_over_the_limit(string url, bool declaresLength)
    {
        await using var app = await _StartAsync();

        using var response = await _PostAsync(app, url, _Over, declaresLength);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
    }

    [Theory]
    [InlineData("/json", true)]
    [InlineData("/json", false)]
    // The endpoint's own metadata wins over its group's.
    [InlineData("/group/unlimited", true)]
    [InlineData("/group/unlimited", false)]
    // A lower-priority limited fallback route must not wrap a higher-priority unlimited route.
    [InlineData("/items/unlimited", true)]
    [InlineData("/items/unlimited", false)]
    [InlineData("/items/disabled", true)]
    [InlineData("/items/disabled", false)]
    public async Task should_run_the_handler_for_a_body_the_limit_allows(string url, bool declaresLength)
    {
        await using var app = await _StartAsync();
        var body = string.Equals(url, "/json", StringComparison.Ordinal) ? _Within : _Over;

        using var response = await _PostAsync(app, url, body, declaresLength);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_answer_413_for_a_form_over_the_limit()
    {
        await using var app = await _StartAsync();
        using var content = new FormUrlEncodedContent([new("name", new string('a', _Limit))]);

        using var response = await app.GetTestClient().PostAsync("/form", content, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Fact]
    public async Task should_refuse_a_declared_length_over_the_limit_before_the_handler_runs()
    {
        await using var app = await _StartAsync();

        using var declared = await _PostAsync(app, "/unread", _Over, declaresLength: true);
        using var streamed = await _PostAsync(app, "/unread", _Over, declaresLength: false);

        declared.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        // Without a declared length the limit applies to what is read, as on Kestrel.
        streamed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private async Task<HttpResponseMessage> _PostAsync(WebApplication app, string url, string json, bool declaresLength)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        using HttpContent content = declaresLength ? new ByteArrayContent(bytes) : new UnknownLengthContent(bytes);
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
        builder.Services.ConfigureHeadlessMinimalApi();
        builder.Services.AddStatusCodesRewriterMiddleware();

        var app = builder.Build();
        app.UseStatusCodesRewriter();
        app.UseExceptionHandler();
        // A server whose body is already being read refuses a new limit.
        app.Use(
            (context, next) =>
            {
                if (
                    context.Request.Path.Equals("/locked-feature", StringComparison.Ordinal)
                    || context.Request.Path.Equals("/locked-unread", StringComparison.Ordinal)
                )
                {
                    context.Features.Set<IHttpMaxRequestBodySizeFeature>(new LockedBodySizeFeature());
                }

                return next(context);
            }
        );
        // Routing placed after the other middleware, which must not turn the limit off.
        app.UseRouting();

        // A component that reads the body before the endpoint runs, as antiforgery does.
        app.Use(
            async (context, next) =>
            {
                if (context.Request.Path.Equals("/read-early", StringComparison.Ordinal))
                {
                    await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
                }

                await next(context);
            }
        );

        var limit = new RequestSizeLimitAttribute(_Limit);
        app.MapPost("/json", (Item item) => item.Name).WithMetadata(limit);
        app.MapPost("/locked-feature", (Item item) => item.Name).WithMetadata(limit);
        app.MapPost("/locked-unread", () => "ran").WithMetadata(limit);
        app.MapPost("/items/unlimited", (Item item) => item.Name);
        app.MapPost("/items/disabled", (Item item) => item.Name).WithMetadata(new DisableRequestSizeLimitAttribute());
        app.MapPost("/items/{id}", (string id, Item item) => $"{id}:{item.Name}").WithMetadata(limit);
        app.MapPost("/raw", async (HttpRequest request, CancellationToken cancellationToken) =>
            {
                using var reader = new StreamReader(request.Body);

                return await reader.ReadToEndAsync(cancellationToken);
            })
            .WithMetadata(limit);
        app.MapPost("/read-early", () => "ran").WithMetadata(limit);
        app.MapPost("/form", ([FromForm] string name) => name).DisableAntiforgery().WithMetadata(limit);
        app.MapPost("/unread", () => "ran").WithMetadata(limit);

        var group = app.MapGroup("/group").WithMetadata(limit);
        group.MapPost("/json", (Item item) => item.Name);
        group.MapPost("/unlimited", (Item item) => item.Name).WithMetadata(new DisableRequestSizeLimitAttribute());

        await app.StartAsync(AbortToken);

        return app;
    }

    private sealed record Item(string Name);

    private sealed class LockedBodySizeFeature : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => true;

        public long? MaxRequestBodySize
        {
            get => 1024;
            set => throw new InvalidOperationException("The request body is already being read.");
        }
    }

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return stream.WriteAsync(bytes).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;

            return false;
        }
    }
}
