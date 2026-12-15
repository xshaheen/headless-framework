// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Api.ServiceDefaults;
using Headless.Context;
using Headless.Http;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

// A form over its limits is a body too large to accept, whichever stack binds it and whoever reads it first, so every
// path answers the same 413 problem.
public sealed class FormLimitProblemDetailsTests : TestBase
{
    private const string _TooManyFields = "too-many-fields";
    private const string _OversizedFile = "oversized-file";
    private const string _LongField = "long-field";
    private const int _BufferBodyLengthLimit = 32;
    private const int _ValueCountLimit = 2;
    private const int _MultipartBodyLengthLimit = 16;
    private const string _ErrorPagePath = "/error";
    private const string _ErrorPageBody = "<p>Something went wrong.</p>";

    public static TheoryData<string, string> OversizedForms =>
        new()
        {
            { "/mvc/form-limits/fields", _TooManyFields },
            { "/mvc/form-limits/file", _OversizedFile },
            { "/minimal/form-limits/fields", _TooManyFields },
            { "/minimal/form-limits/file", _OversizedFile },
            { "/middleware/form-limits", _TooManyFields },
            { "/middleware/form-limits", _OversizedFile },
        };

    // FormOptions.BufferBody on: the stream that buffers the body refuses it, not the form reader.
    public static TheoryData<string, string> OversizedBufferedForms =>
        new()
        {
            { "/mvc/form-limits/fields", _LongField },
            { "/mvc/form-limits/file", _OversizedFile },
            { "/minimal/form-limits/fields", _LongField },
            { "/minimal/form-limits/file", _OversizedFile },
            { "/middleware/form-limits", _LongField },
            { "/middleware/form-limits", _OversizedFile },
        };

    [Theory]
    [MemberData(nameof(OversizedForms))]
    public async Task should_answer_413_problem_details_when_a_form_exceeds_its_limits(string path, string form)
    {
        // given - the Test environment, where ASP.NET Core alone would not throw on a Minimal API binding failure
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var content = _CreateForm(form);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then
        await _VerifyPayloadTooLargeAsync(response);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields")]
    [InlineData("/minimal/form-limits/fields")]
    [InlineData("/middleware/form-limits")]
    public async Task should_answer_413_problem_details_when_a_form_exceeds_the_server_body_size_limit(string path)
    {
        // given - Kestrel refuses the body itself, before any form limit is reached
        await using var app = await _CreateAppAsync(maxRequestBodySize: 8);
        using var client = _CreateClient(app);
        using var content = new FormUrlEncodedContent([new("name", "a long enough value")]);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then
        await _VerifyPayloadTooLargeAsync(response);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields")]
    [InlineData("/minimal/form-limits/fields")]
    [InlineData("/middleware/form-limits")]
    public async Task should_answer_413_without_a_problem_body_when_the_client_takes_no_json(string path)
    {
        // given - a client that accepts only plain text gets the host's default response, with the request's status
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = _CreateForm(_TooManyFields) };
        request.Headers.Accept.ParseAdd("text/plain");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields")]
    [InlineData("/minimal/form-limits/fields")]
    public async Task should_keep_the_bad_request_problem_when_use_headless_runs_no_exception_handler(string path)
    {
        // given - without the exception handler a thrown binding failure would reach the server and close the connection
        await using var app = await _CreateAppAsync(useExceptionHandler: false);
        using var client = _CreateClient(app);
        using var content = _CreateForm(_TooManyFields);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields")]
    [InlineData("/minimal/form-limits/fields")]
    public async Task should_keep_the_plain_400_when_the_app_builds_its_own_pipeline_without_use_headless(string path)
    {
        // given - the services are registered, but nothing added the exception handler middleware, so a thrown
        // binding failure would reach the server
        using var logs = new RecordingLoggerProvider();
        await using var app = await _CreateOwnPipelineAppAsync(logs);
        using var client = _CreateClient(app);
        using var content = _CreateForm(_TooManyFields);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then - the answer ASP.NET Core and MVC give without the framework's pipeline, and nothing unhandled
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields", "application/json")]
    [InlineData("/minimal/form-limits/fields", "application/json")]
    [InlineData("/middleware/form-limits", "application/json")]
    [InlineData("/mvc/form-limits/fields", "text/plain")]
    [InlineData("/minimal/form-limits/fields", "text/plain")]
    [InlineData("/middleware/form-limits", "text/plain")]
    public async Task should_log_a_form_over_its_limits_at_debug_and_never_as_an_error(string path, string accept)
    {
        // given - a client error, so it must not page anyone, whatever the client accepts
        using var logs = new RecordingLoggerProvider();
        await using var app = await _CreateAppAsync(logs: logs);
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = _CreateForm(_TooManyFields) };
        request.Headers.Accept.ParseAdd(accept);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        logs.Entries.Should().ContainSingle(e => e.EventId.Id == 5015).Which.Level.Should().Be(LogLevel.Debug);
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields")]
    [InlineData("/minimal/form-limits/fields")]
    [InlineData("/middleware/form-limits")]
    public async Task should_render_the_app_error_page_for_a_browser_without_logging_an_error(string path)
    {
        // given - an app with its own error page, and a browser form post that accepts only HTML
        using var logs = new RecordingLoggerProvider();
        await using var app = await _CreateAppAsync(logs: logs, exceptionHandlerPath: _ErrorPagePath);
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = _CreateForm(_TooManyFields) };
        request.Headers.Accept.ParseAdd("text/html");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then - the app's page, with the request's status, and nothing an operator would be paged for
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(_ErrorPageBody);
        logs.Entries.Should().ContainSingle(e => e.EventId.Id == 5015).Which.Level.Should().Be(LogLevel.Debug);
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task should_answer_400_bad_request_when_middleware_reads_a_malformed_form()
    {
        // given - multipart without a boundary is malformed, and middleware reads it before any endpoint binds it
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var content = _CreateMalformedForm();

        // when
        using var response = await client.PostAsync("/middleware/form-limits", content, AbortToken);

        // then - the same answer an MVC action or a Minimal API endpoint gives when it binds that body
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, json);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.BadRequest);
        // The form reader's message stays out of the body.
        json.Should().NotContain("boundary");
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData("text/plain")]
    public async Task should_log_a_malformed_form_read_by_middleware_at_debug_and_never_as_an_error(string accept)
    {
        // given - a client error, so it must not page anyone, whatever the client accepts
        using var logs = new RecordingLoggerProvider();
        await using var app = await _CreateAppAsync(logs: logs);
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/middleware/form-limits")
        {
            Content = _CreateMalformedForm(),
        };
        request.Headers.Accept.ParseAdd(accept);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        logs.Entries.Should().ContainSingle(e => e.EventId.Id == 5015).Which.Level.Should().Be(LogLevel.Debug);
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields", _TooManyFields)]
    [InlineData("/mvc/form-limits/file", _OversizedFile)]
    [InlineData("/minimal/form-limits/fields", _TooManyFields)]
    [InlineData("/minimal/form-limits/file", _OversizedFile)]
    public async Task should_answer_bad_request_on_both_stacks_when_the_app_turns_throw_on_bad_request_off(
        string path,
        string form
    )
    {
        // given - the request delegate factory then answers 400 itself, and MVC follows the same switch
        await using var app = await _CreateAppAsync(throwOnBadRequest: false);
        using var client = _CreateClient(app);
        using var content = _CreateForm(form);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields")]
    [InlineData("/minimal/form-limits/fields")]
    public async Task should_answer_400_when_the_form_is_malformed(string path)
    {
        // given - a multipart body without a boundary is malformed, not too large
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var content = _CreateMalformedForm();

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields")]
    [InlineData("/minimal/form-limits/fields")]
    [InlineData("/middleware/form-limits")]
    public async Task should_accept_a_form_within_its_limits(string path)
    {
        // given
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var content = new FormUrlEncodedContent([new("name", "a"), new("note", "b")]);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_answer_500_when_application_code_throws_its_own_invalid_data_exception()
    {
        // given - InvalidDataException is a general BCL type; only the form reader's own errors are the client's fault
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var response = await client.PostAsync("/minimal/form-limits/app-error", content: null, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
    }

    [Theory]
    [MemberData(nameof(OversizedBufferedForms))]
    public async Task should_answer_413_problem_details_when_a_buffered_form_exceeds_its_buffer_limit(
        string path,
        string form
    )
    {
        // given
        await using var app = await _CreateAppAsync(bufferBodyLengthLimit: _BufferBodyLengthLimit);
        using var client = _CreateClient(app);
        using var content = _CreateForm(form);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then - the same answer as a form over any other FormOptions limit
        await _VerifyPayloadTooLargeAsync(response);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields", "application/json")]
    [InlineData("/minimal/form-limits/fields", "application/json")]
    [InlineData("/middleware/form-limits", "application/json")]
    [InlineData("/mvc/form-limits/fields", "text/plain")]
    [InlineData("/minimal/form-limits/fields", "text/plain")]
    [InlineData("/middleware/form-limits", "text/plain")]
    public async Task should_log_a_buffered_form_over_its_buffer_limit_at_debug_and_never_as_an_error(
        string path,
        string accept
    )
    {
        // given - a client error, so it must not page anyone, whatever the client accepts
        using var logs = new RecordingLoggerProvider();
        await using var app = await _CreateAppAsync(logs: logs, bufferBodyLengthLimit: _BufferBodyLengthLimit);
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = _CreateForm(_LongField) };
        request.Headers.Accept.ParseAdd(accept);

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        logs.Entries.Should().ContainSingle(e => e.EventId.Id == 5015).Which.Level.Should().Be(LogLevel.Debug);
        logs.Entries.Should().NotContain(e => e.Level >= LogLevel.Error);
    }

    [Theory]
    [InlineData("/mvc/form-limits/fields")]
    [InlineData("/minimal/form-limits/fields")]
    public async Task should_answer_bad_request_for_a_buffered_form_over_its_limit_when_the_app_turns_throw_on_bad_request_off(
        string path
    )
    {
        // given - both stacks follow the switch, as for every other form limit
        await using var app = await _CreateAppAsync(
            throwOnBadRequest: false,
            bufferBodyLengthLimit: _BufferBodyLengthLimit
        );
        using var client = _CreateClient(app);
        using var content = _CreateForm(_LongField);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task should_keep_the_400_when_an_endpoint_rejects_a_buffered_form_within_its_limit()
    {
        // given - the form was read whole, and the endpoint answered 400 for its own reason
        await using var app = await _CreateAppAsync(bufferBodyLengthLimit: _BufferBodyLengthLimit);
        using var client = _CreateClient(app);
        using var content = new FormUrlEncodedContent([new("name", "a")]);

        // when
        using var response = await client.PostAsync("/minimal/form-limits/rejects", content, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
    }

    [Theory]
    [InlineData("/minimal/form-limits/app-io-error")]
    [InlineData("/minimal/form-limits/response-buffer")]
    public async Task should_answer_500_when_an_io_exception_with_the_buffer_limit_message_is_not_the_request_buffer(
        string path
    )
    {
        // given - the application's own IOException, and the response-side buffering stream over its limit, both
        // carry the request buffer's message while a buffered form is posted
        await using var app = await _CreateAppAsync(bufferBodyLengthLimit: _BufferBodyLengthLimit);
        using var client = _CreateClient(app);
        using var content = new FormUrlEncodedContent([new("name", "a")]);

        // when
        using var response = await client.PostAsync(path, content, AbortToken);

        // then - a server fault, not the client's 413
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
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
        // The form reader's message names the configured limit; the body keeps exception text out.
        json.Should().NotContain("exceeded");
    }

    // Multipart without a boundary: the form reader cannot parse it, whatever its size.
    private static ByteArrayContent _CreateMalformedForm()
    {
        var content = new ByteArrayContent("name=a"u8.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");
        return content;
    }

    private static HttpContent _CreateForm(string form)
    {
        if (string.Equals(form, _LongField, StringComparison.Ordinal))
        {
            return new FormUrlEncodedContent([new("name", new string('a', _BufferBodyLengthLimit * 4))]);
        }

        if (string.Equals(form, _TooManyFields, StringComparison.Ordinal))
        {
            return new FormUrlEncodedContent([new("name", "a"), new("note", "b"), new("extra", "c")]);
        }

#pragma warning disable CA2000 // False positive: the multipart content owns its part and disposes it with itself.
        return new MultipartFormDataContent
        {
            { new ByteArrayContent(new byte[_MultipartBodyLengthLimit * 4]), "file", "file.bin" },
        };
#pragma warning restore CA2000
    }

    private async Task<WebApplication> _CreateAppAsync(
        bool throwOnBadRequest = true,
        long? maxRequestBodySize = null,
        bool useExceptionHandler = true,
        RecordingLoggerProvider? logs = null,
        string? exceptionHandlerPath = null,
        long? bufferBodyLengthLimit = null
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
        });
        _Record(builder, logs);
        builder.Services.AddAuthentication();
        builder.Services.ConfigureHeadlessMvc();
        builder.Services.AddControllers().AddApplicationPart(typeof(FormLimitsController).Assembly);
        builder.Services.Configure<FormOptions>(options =>
        {
            if (bufferBodyLengthLimit is { } bufferLimit)
            {
                // Only the buffer limit is small enough to reach.
                options.BufferBody = true;
                options.BufferBodyLengthLimit = bufferLimit;
                return;
            }

            options.ValueCountLimit = _ValueCountLimit;
            options.MultipartBodyLengthLimit = _MultipartBodyLengthLimit;
        });

        if (maxRequestBodySize is { } maxBody)
        {
            builder.Services.Configure<KestrelServerOptions>(options => options.Limits.MaxRequestBodySize = maxBody);
        }

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
            options.UseExceptionHandler = useExceptionHandler;
            options.ExceptionHandlerPath = exceptionHandlerPath;
        });

        if (!throwOnBadRequest)
        {
            // The documented opt-out: after UseHeadless, which turns the option on, and before any endpoint is mapped.
            app.Services.GetRequiredService<IOptions<RouteHandlerOptions>>().Value.ThrowOnBadRequest = false;
        }

        // Middleware that reads the form before any endpoint binds it, as a request fingerprint or an audit step does.
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments("/middleware", StringComparison.Ordinal),
            branch =>
                branch.Use(
                    async (context, next) =>
                    {
                        await context.Request.ReadFormAsync(context.RequestAborted);
                        await next(context);
                    }
                )
        );

        app.MapHeadlessEndpoints();
        app.MapControllers();

        var minimal = app.MapGroup("/minimal/form-limits").DisableAntiforgery();
        minimal.MapPost("fields", ([FromForm] string? name, [FromForm] string? note) => Results.Ok());
        minimal.MapPost("file", (IFormFile file) => Results.Ok(file.Length));
        minimal.MapPost("app-error", IResult () => throw new InvalidDataException("The archive is corrupt."));
        minimal.MapPost("rejects", ([FromForm] string? name) => Results.BadRequest());
        minimal.MapPost("app-io-error", IResult () => throw new IOException("Buffer limit exceeded."));
        minimal.MapPost(
            "response-buffer",
            async Task<IResult> () =>
            {
                await using var buffer = new FileBufferingWriteStream(memoryThreshold: 4, bufferLimit: 8);
                await buffer.WriteAsync(new byte[64], AbortToken);
                return Results.Ok();
            }
        );
        app.MapPost("/middleware/form-limits", () => Results.Ok()).DisableAntiforgery();
        app.Map(_ErrorPagePath, () => Results.Content(_ErrorPageBody, "text/html")).DisableAntiforgery();

        await app.StartAsync(AbortToken);
        return app;
    }

    // An app that registers the problem-details services and MVC defaults but builds its own pipeline: no AddHeadless,
    // no UseHeadless, and no exception handler middleware.
    private static async Task<WebApplication> _CreateOwnPipelineAppAsync(RecordingLoggerProvider logs)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _Record(builder, logs);
        // The services AddHeadless would register for the problem-details creator; this host has no AddHeadless.
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.ConfigureHeadlessMvc();
        builder.Services.AddControllers().AddApplicationPart(typeof(FormLimitsController).Assembly);
        builder.Services.Configure<FormOptions>(options => options.ValueCountLimit = _ValueCountLimit);

        var app = builder.Build();
        app.MapControllers();
        app.MapGroup("/minimal/form-limits")
            .DisableAntiforgery()
            .MapPost("fields", ([FromForm] string? name, [FromForm] string? note) => Results.Ok());

        await app.StartAsync(AbortToken);
        return app;
    }

    private static void _Record(WebApplicationBuilder builder, RecordingLoggerProvider? logs)
    {
        if (logs is null)
        {
            return;
        }

        // A rule for this provider alone, so the host's own minimum level does not hide the Debug entries asserted on.
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<RecordingLoggerProvider>(category: null, LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
    }

    private static HttpClient _CreateClient(WebApplication app)
    {
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }
}

[ApiController]
[Route("mvc/form-limits")]
public sealed class FormLimitsController : ControllerBase
{
    [HttpPost("fields")]
    public IActionResult PostFields([FromForm] FormLimitsRequest request)
    {
        return Ok(request.Name);
    }

    [HttpPost("file")]
    public IActionResult PostFile(IFormFile file)
    {
        return Ok(file.Length);
    }
}

public sealed class FormLimitsRequest
{
    public string? Name { get; init; }

    public string? Note { get; init; }
}
