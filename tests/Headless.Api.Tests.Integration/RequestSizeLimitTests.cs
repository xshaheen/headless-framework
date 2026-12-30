// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using System.Text;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Api.ServiceDefaults;
using Headless.Http;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using BadHttpRequestException = Microsoft.AspNetCore.Http.BadHttpRequestException;

namespace Tests;

public sealed class RequestSizeLimitTests : TestBase
{
    private const int _Limit = 4096;
    private static readonly string _OversizedName = new('a', 5000);

    public static TheoryData<string, bool, bool> OversizedHttp11Cases =>
        new()
        {
            { "/minimal/items", false, true },
            { "/minimal/items", true, true },
            { "/minimal/items", false, false },
            { "/minimal/items", true, false },
            { "/minimal/unread", false, true },
            { "/mvc/items", false, true },
            { "/mvc/items", true, true },
        };

    [Theory]
    [MemberData(nameof(OversizedHttp11Cases))]
    public async Task should_set_connection_close_on_http11_413_for_fixed_length_and_chunked_bodies(
        string path,
        bool chunked,
        bool expectContinue
    )
    {
        // given - a real Kestrel HTTP/1.1 host with an endpoint carrying [RequestSizeLimit(4096)]
        await using var app = await _CreateAppAsync(HttpProtocols.Http1);
        using var client = _CreateClient(app, expectContinue);
        using var request = await _CreateOversizedRequestAsync(path, chunked, HttpVersion.Version11);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then - fixed-length rejections announce Connection: close just like Kestrel's chunked 413, without duplicating it
        await _VerifyPayloadTooLargeAsync(response);
        response.Headers.ConnectionClose.Should().BeTrue();
        response
            .Headers.Connection.Should()
            .ContainSingle(v => string.Equals(v, "close", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_allow_a_followup_request_on_the_same_client_after_fixed_length_413(bool expectContinue)
    {
        // given
        await using var app = await _CreateAppAsync(HttpProtocols.Http1);
        using var client = _CreateClient(app, expectContinue);
        using var oversized = await _CreateOversizedRequestAsync(
            "/minimal/items",
            chunked: false,
            HttpVersion.Version11
        );

        // when - reject oversized body, then send a valid body through the same HttpClient pool
        using var rejected = await client.SendAsync(oversized, AbortToken);
        using var valid = await client.PostAsJsonAsync("/minimal/items", new RequestSizeLimitPayload("ok"), AbortToken);

        // then
        rejected.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        rejected.Headers.ConnectionClose.Should().BeTrue();
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("/minimal/items", null)]
    [InlineData("/mvc/items", null)]
    [InlineData("/minimal/items", "/error")]
    public async Task should_set_connection_close_on_http11_413_when_client_does_not_accept_json(
        string path,
        string? exceptionHandlerPath
    )
    {
        // given - browser-style client accepting only HTML, with or without an error page
        await using var app = await _CreateAppAsync(HttpProtocols.Http1, exceptionHandlerPath: exceptionHandlerPath);
        using var client = _CreateClient(app, expectContinue: true);
        using var request = await _CreateOversizedRequestAsync(path, chunked: false, HttpVersion.Version11);
        request.Headers.Accept.ParseAdd("text/html");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Headers.ConnectionClose.Should().BeTrue();
        if (exceptionHandlerPath is not null)
        {
            (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("<p>Too large</p>");
        }
    }

    [Theory]
    [InlineData("/minimal/items")]
    [InlineData("/mvc/items")]
    public async Task should_not_emit_connection_close_on_http2_413(string path)
    {
        // given - HTTP/2 forbids connection-specific headers (RFC 9113 §8.2.2)
        await using var app = await _CreateAppAsync(HttpProtocols.Http2);
        using var client = _CreateClient(app, expectContinue: false);
        using var request = await _CreateOversizedRequestAsync(path, chunked: false, HttpVersion.Version20);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.Version.Should().Be(HttpVersion.Version20);
        await _VerifyPayloadTooLargeAsync(response);
        response.Headers.ConnectionClose.Should().BeNull();
        response.Headers.Connection.Should().BeEmpty();
    }

    [Fact]
    public async Task should_set_connection_close_on_http11_413_without_headless_problem_details_handler()
    {
        // given - standalone ConfigureHeadlessMinimalApi() + ASP.NET Core ProblemDetails without HeadlessApiExceptionHandler
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1)
        );
        builder.Services.AddProblemDetails();
        builder.Services.ConfigureHeadlessMinimalApi();

        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.MapPost("/minimal/items", (RequestSizeLimitPayload body) => TypedResults.Ok(body.Name))
            .WithMetadata(new RequestSizeLimitAttribute(_Limit));
        await app.StartAsync(AbortToken);

        using var client = _CreateClient(app, expectContinue: true);
        using var request = await _CreateOversizedRequestAsync("/minimal/items", chunked: false, HttpVersion.Version11);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Headers.ConnectionClose.Should().BeTrue();
    }

    [Fact]
    public async Task should_set_connection_close_on_http11_413_without_exception_handler()
    {
        // given - UseExceptionHandler disabled so the thrown 413 escapes directly to Kestrel
        await using var app = await _CreateAppAsync(HttpProtocols.Http1, useExceptionHandler: false);
        using var client = _CreateClient(app, expectContinue: true);
        using var request = await _CreateOversizedRequestAsync("/minimal/items", chunked: false, HttpVersion.Version11);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Headers.ConnectionClose.Should().BeTrue();
    }

    [Theory]
    [InlineData("/minimal/items")]
    [InlineData("/mvc/items")]
    public async Task should_set_connection_close_on_http11_413_when_app_middleware_answers_the_exception(string path)
    {
        // given - the app's own middleware catches the 413 before any exception handler sees it
        await using var app = await _CreateAppAsync(HttpProtocols.Http1, answerInAppMiddleware: true);
        using var client = _CreateClient(app, expectContinue: true);
        using var request = await _CreateOversizedRequestAsync(path, chunked: false, HttpVersion.Version11);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("app answer");
        response.Headers.ConnectionClose.Should().BeTrue();
    }

    [Fact]
    public async Task should_not_announce_connection_close_on_a_form_limit_413_within_the_body_limit()
    {
        // given - Kestrel can drain this body, so the connection stays reusable
        await using var app = await _CreateAppAsync(HttpProtocols.Http1);
        using var client = _CreateClient(app, expectContinue: false);
        using var form = new FormUrlEncodedContent([new("name", new string('a', 64))]);

        // when
        using var response = await client.PostAsync("/minimal/form", form, AbortToken);

        // then
        await _VerifyPayloadTooLargeAsync(response);
        response.Headers.ConnectionClose.Should().BeNull();
    }

    private static async Task<HttpRequestMessage> _CreateOversizedRequestAsync(
        string path,
        bool chunked,
        Version httpVersion
    )
    {
        HttpContent content;
        if (chunked)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new RequestSizeLimitPayload(_OversizedName)));
            content = new StreamContent(new Headless.IO.NonSeekableStream(new MemoryStream(bytes)));
            content.Headers.ContentType = new("application/json");
        }
        else
        {
            content = JsonContent.Create(new RequestSizeLimitPayload(_OversizedName));
            await content.LoadIntoBufferAsync(AbortToken);
        }

        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = content,
            Version = httpVersion,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };

        if (httpVersion == HttpVersion.Version11)
        {
            request.Headers.TransferEncodingChunked = chunked;
        }

        return request;
    }

    private static async Task _VerifyPayloadTooLargeAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, json);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status413PayloadTooLarge);
        root.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.PayloadTooLarge);
        root.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.PayloadTooLarge);
        root.GetProperty("detail").GetString().Should().Be(ApiMessagesText.Problem.PayloadTooLarge());
    }

    private static HttpClient _CreateClient(WebApplication app, bool expectContinue)
    {
        var handler = new SocketsHttpHandler { Expect100ContinueTimeout = Timeout.InfiniteTimeSpan };
        var client = new HttpClient(handler, disposeHandler: true) { BaseAddress = new Uri(app.Urls.Single()) };
        client.DefaultRequestHeaders.ExpectContinue = expectContinue;
        return client;
    }

    private static async Task<WebApplication> _CreateAppAsync(
        HttpProtocols protocols,
        bool useExceptionHandler = true,
        string? exceptionHandlerPath = null,
        bool answerInAppMiddleware = false
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = protocols)
        );
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
        });
        builder.Services.AddAuthentication();
        builder.Services.ConfigureHeadlessMvc();
        builder.Services.AddControllers().AddApplicationPart(typeof(RequestSizeLimitKestrelController).Assembly);

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
            options.UseExceptionHandler = useExceptionHandler;
            options.ExceptionHandlerPath = exceptionHandlerPath;
        });

        if (answerInAppMiddleware)
        {
            app.Use(
                async (context, next) =>
                {
                    try
                    {
                        await next(context);
                    }
                    catch (BadHttpRequestException exception)
                    {
                        context.Response.Clear();
                        context.Response.StatusCode = exception.StatusCode;
                        await context.Response.WriteAsync("app answer", AbortToken);
                    }
                }
            );
        }

        app.MapHeadlessEndpoints();
        app.MapControllers();

        var limit = new RequestSizeLimitAttribute(_Limit);
        app.MapPost("/minimal/items", (RequestSizeLimitPayload body) => TypedResults.Ok(body.Name)).WithMetadata(limit);
        app.MapPost("/minimal/unread", () => TypedResults.Ok()).WithMetadata(limit);
        app.MapPost("/minimal/form", ([FromForm] string name) => TypedResults.Ok(name))
            .WithFormOptions(valueLengthLimit: 16)
            .DisableAntiforgery();
        app.Map("/error", () => Results.Content("<p>Too large</p>", "text/html"));

        await app.StartAsync(AbortToken);
        return app;
    }
}

[ApiController]
[Route("mvc")]
public sealed class RequestSizeLimitKestrelController : ControllerBase
{
    [HttpPost("items")]
    [RequestSizeLimit(4096)]
    public IActionResult Post([FromBody] RequestSizeLimitPayload body) => Ok(body.Name);
}

public sealed record RequestSizeLimitPayload(string Name);
