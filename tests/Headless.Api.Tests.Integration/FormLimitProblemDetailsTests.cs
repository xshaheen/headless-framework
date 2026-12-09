// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Api.ServiceDefaults;
using Headless.Http;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

// A form over its limits is a body too large to accept, whichever stack binds it and whoever reads it first, so every
// path answers the same 413 problem.
public sealed class FormLimitProblemDetailsTests : TestBase
{
    private const string _TooManyFields = "too-many-fields";
    private const string _OversizedFile = "oversized-file";
    private const int _ValueCountLimit = 2;
    private const int _MultipartBodyLengthLimit = 16;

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

    [Fact]
    public async Task should_leave_a_malformed_form_read_by_middleware_to_the_host_default()
    {
        // given - the form reader's malformed-form error is not a limit, so the handler does not claim it
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);
        using var content = new ByteArrayContent("name=a"u8.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");

        // when
        using var response = await client.PostAsync("/middleware/form-limits", content, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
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
        using var content = new ByteArrayContent("name=a"u8.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("multipart/form-data");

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
    public async Task should_answer_500_when_application_code_throws_a_limit_like_invalid_data_exception()
    {
        // given - InvalidDataException is a general BCL type; only the form reader's limit errors mean 413
        await using var app = await _CreateAppAsync();
        using var client = _CreateClient(app);

        // when
        using var response = await client.PostAsync("/minimal/form-limits/app-error", content: null, AbortToken);

        // then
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
        root.GetProperty("detail").GetString().Should().Be(Messages.problem_payload_too_large);
        // The form reader's message names the configured limit; the body keeps exception text out.
        json.Should().NotContain("exceeded");
    }

    private static HttpContent _CreateForm(string form)
    {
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
        bool? throwOnBadRequest = null,
        long? maxRequestBodySize = null,
        bool useExceptionHandler = true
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
        builder.Services.AddAuthentication();
        builder.Services.ConfigureHeadlessMvc();
        builder.Services.AddControllers().AddApplicationPart(typeof(FormLimitsController).Assembly);
        builder.Services.Configure<FormOptions>(options =>
        {
            options.ValueCountLimit = _ValueCountLimit;
            options.MultipartBodyLengthLimit = _MultipartBodyLengthLimit;
        });

        if (throwOnBadRequest is { } throwOnBad)
        {
            builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = throwOnBad);
        }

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
        });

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
        minimal.MapPost(
            "app-error",
            IResult () => throw new InvalidDataException("Form value count limit 1 exceeded.")
        );
        app.MapPost("/middleware/form-limits", () => Results.Ok()).DisableAntiforgery();

        await app.StartAsync(AbortToken);
        return app;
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
