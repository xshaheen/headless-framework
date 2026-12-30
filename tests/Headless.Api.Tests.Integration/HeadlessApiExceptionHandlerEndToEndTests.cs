// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Mime;
using FluentValidation.Results;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

#pragma warning disable MA0025 // Implement the functionality instead of throwing NotImplementedException
namespace Tests;

public sealed class HeadlessApiExceptionHandlerEndToEndTests : TestBase
{
    [Fact]
    public async Task should_map_missing_tenant_context_exception_to_normalized_403()
    {
        // given - AddHeadlessProblemDetails auto-registers the tenancy handler
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw new MissingTenantContextException()
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var contentType = response.Content.Headers.ContentType;
        contentType.Should().NotBeNull();
        contentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.GetProperty("status").GetInt32().Should().Be(403);
        root.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.Forbidden);
        root.GetProperty("detail").GetString().Should().Be(TenancyErrors.TenantRequired().Message);
        root.GetProperty("error").GetProperty("code").GetString().Should().Be(TenancyErrors.Codes.TenantRequired);
        root.GetProperty("traceId").GetString().Should().NotBeNullOrWhiteSpace();
        root.GetProperty("instance").GetString().Should().Be("/throw");
    }

    [Fact]
    public async Task should_not_leak_exception_message_data_or_inner_exception_in_response_body()
    {
        // given - exception with sensitive message, Data value, and inner exception
        var sensitiveInner = new InvalidOperationException("INNER_SECRET_DETAIL_query=user-id-42");
        var exception = new MissingTenantContextException("CUSTOM_OUTER_MESSAGE_with_sensitive_data", sensitiveInner);
        exception.Data["Sensitive.Layer.Tag"] = "SENSITIVE_LAYER_TAG";

        await using var app = await _CreateAppAsync(handlerSetup: _ => { }, endpoint: () => throw exception);
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().NotContain("INNER_SECRET_DETAIL");
        body.Should().NotContain("CUSTOM_OUTER_MESSAGE");
        body.Should().NotContain("SENSITIVE_LAYER_TAG");
        body.Should().NotContain("Sensitive.Layer.Tag");
        body.Should().Contain(TenancyErrors.Codes.TenantRequired);
    }

    // A client tells a 401, a 403, and a 409 apart by code alone, so each exception that names no code must
    // answer with its own status's default code. The literals pin the wire values a non-.NET client compares against.
    [Theory]
    [InlineData("unauthenticated", 401, "g:unauthenticated")]
    [InlineData("forbidden", 403, "g:forbidden")]
    [InlineData("conflict", 409, "g:conflict")]
    public async Task should_answer_an_exception_without_a_code_with_its_status_default_code_on_minimal_api(
        string kind,
        int status,
        string code
    )
    {
        // given
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw MessageOnlyException(kind)
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        await _AssertDefaultCodeAsync(response, status, code);
    }

    [Theory]
    [InlineData("unauthenticated", 401, "g:unauthenticated")]
    [InlineData("forbidden", 403, "g:forbidden")]
    [InlineData("conflict", 409, "g:conflict")]
    public async Task should_answer_an_exception_without_a_code_with_its_status_default_code_on_mvc(
        string kind,
        int status,
        string code
    )
    {
        // given
        await using var app = await _CreateMvcAppAsync();
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync($"/mvc/throw-message-only/{kind}", AbortToken);

        // then
        await _AssertDefaultCodeAsync(response, status, code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_answer_503_to_a_database_timeout_on_minimal_api_and_mvc(bool useMvc)
    {
        // given
        await using var app = useMvc
            ? await _CreateMvcAppAsync()
            : await _CreateAppAsync(handlerSetup: _ => { }, endpoint: () => throw DatabaseTimeout());
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync(useMvc ? "/mvc/throw-database-timeout" : "/throw", AbortToken);

        // then
        response.Headers.RetryAfter.Should().BeNull();
        await _AssertDefaultCodeAsync(response, 503, "g:unavailable");
    }

    // The level is Debug, so a host that keeps the default levels gets no entry for a client's failure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_log_why_a_request_was_refused_on_minimal_api_and_mvc(bool useMvc)
    {
        // given
        using var logs = new CapturingLoggerProvider();
        void configure(IServiceCollection services)
        {
            // the category the guide tells an application to turn up
            services.AddLogging(logging =>
                logging.AddFilter("Headless.Api.HeadlessApiExceptionHandler", LogLevel.Debug).AddProvider(logs)
            );
        }

        await using var app = useMvc
            ? await _CreateMvcAppAsync(configure)
            : await _CreateAppAsync(configure, endpoint: () => throw MessageOnlyException("conflict"));
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync(useMvc ? "/mvc/throw-message-only/conflict" : "/throw", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        logs.Entries.Should()
            .ContainSingle(e => e.EventId.Id == 5017)
            .Which.Should()
            .Match<LogEntry>(e => e.Level == LogLevel.Debug && e.Exception is ConflictException);
    }

    [Fact]
    public async Task should_map_conflict_exception_to_normalized_409()
    {
        // given
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw Error.Conflict("conflict_code", "Already exists")
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var contentType = response.Content.Headers.ContentType;
        contentType.Should().NotBeNull();
        contentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(409);
        root.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.Conflict);
        root.GetProperty("traceId").GetString().Should().NotBeNullOrWhiteSpace();
        // The thrown error keeps its own code through the pipeline.
        root.GetProperty("error").GetProperty("code").GetString().Should().Be("conflict_code");
    }

    [Fact]
    public async Task should_map_a_server_side_timeout_exception_to_normalized_503()
    {
        // given - a dependency call (cache factory, Redis, a database command) that timed out on the server
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw new TimeoutException("cache factory timed out")
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then - a server fault, never 408, which tells clients (and browsers, unprompted) to resend the request
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.Should().BeNull();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        doc.RootElement.GetProperty("status").GetInt32().Should().Be(503);
    }

    [Fact]
    public async Task should_map_lock_acquisition_timeout_to_normalized_503_resource_busy()
    {
        // given
        const string sentinel = "LEAKED-LOCKED-RESOURCE";
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw new LockAcquisitionTimeoutException("Wallet:" + sentinel)
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then — server-side contention, with no invented Retry-After and no resource name in the body
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.RetryAfter.Should().BeNull();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        json.Should().NotContain(sentinel);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(503);
        root.TryGetProperty("retryAfter", out _).Should().BeFalse();
        root.GetProperty("error").GetProperty("code").GetString().Should().Be(DistributedLockErrors.Codes.ResourceBusy);
    }

    [Fact]
    public async Task should_map_unavailable_to_normalized_503_that_no_cache_stores()
    {
        // given - a dependency outage whose own text names the server
        const string sentinel = "LEAKED-REDIS-HOST";
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () =>
                throw Error
                    .Unavailable()
                    .ToException(
                        new InvalidOperationException(sentinel + ":6379 refused the connection"),
                        "The counter store is unavailable."
                    )
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then - a cache in front of the app must not keep serving the outage after the dependency recovers
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.RetryAfter.Should().BeNull();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        json.Should().NotContain(sentinel);

        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("status").GetInt32().Should().Be(503);
    }

    [Fact]
    public async Task should_map_tenant_mismatch_exception_to_normalized_403_without_tenant_ids()
    {
        // given
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw new TenantMismatchException("LEAKED-REQUESTED-TENANT", "LEAKED-CURRENT-TENANT")
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var json = await response.Content.ReadAsStringAsync(AbortToken);
        json.Should().NotContain("LEAKED-");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(403);
        root.GetProperty("error").GetProperty("code").GetString().Should().Be(TenancyErrors.Codes.TenantMismatch);
    }

    [Fact]
    public async Task should_map_cross_tenant_write_exception_to_normalized_409()
    {
        // given
        const string sentinel = "LEAKED-CROSS-TENANT-WRITE";
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw new CrossTenantWriteException(entityType: sentinel, operation: "Modified")
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var contentType = response.Content.Headers.ContentType;
        contentType.Should().NotBeNull();
        contentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        json.Should().NotContain(sentinel);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(409);
        root.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.Conflict);
        root.GetProperty("error").GetProperty("code").GetString().Should().Be(TenancyErrors.Codes.CrossTenantWrite);
    }

    [Fact]
    public async Task should_map_validation_exception_to_normalized_422()
    {
        // given
        var failures = new[] { new ValidationFailure("Name", "Name is required") { ErrorCode = "NotEmpty" } };
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw new FluentValidation.ValidationException(failures)
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var contentType = response.Content.Headers.ContentType;
        contentType.Should().NotBeNull();
        contentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(422);
        root.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.UnprocessableEntity);
        root.GetProperty("traceId").GetString().Should().NotBeNullOrWhiteSpace();
        // The field-errors extension is preserved through the pipeline.
        root.TryGetProperty("errors", out _).Should().BeTrue();
    }

    [Fact]
    public async Task should_pass_through_non_tenancy_exceptions()
    {
        // given
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw new InvalidOperationException("not tenancy")
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then - the tenancy handler returned false; the default 500 page (or empty body) is sent
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);

        // Negative assertion: response is not the tenancy 403 shape — the unique tenancy code
        // is the identifier; title is shared `forbidden` so it can't be used to distinguish.
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().NotContain(TenancyErrors.Codes.TenantRequired);
    }

    [Theory]
    [InlineData("NotFoundException")]
    [InlineData("DbUpdateConcurrencyException")]
    [InlineData("TimeoutException")]
    [InlineData("NotImplementedException")]
    public async Task should_not_leak_sentinel_message_in_response_body_for_mapped_exception(string kind)
    {
        // given - a sentinel string that must never appear in any response body for any mapped
        // exception type. Note: ConflictException and ValidationException intentionally expose the
        // caller-provided Error / FailureMessage payloads via the `errors` extension —
        // covered by other tests; not asserted here as those payloads are part of the contract.
        const string sentinel = "LEAKED-SENTINEL-XYZ";
        Action endpoint = kind switch
        {
            "NotFoundException" => () =>
                throw Error.NotFound("order:not_found", "The order does not exist.").ToException(message: sentinel),
            "DbUpdateConcurrencyException" => () => throw new DbUpdateConcurrencyException(sentinel),
            "TimeoutException" => () => throw new TimeoutException(sentinel),
            "NotImplementedException" => () => throw new NotImplementedException(sentinel),
            _ => throw new InvalidOperationException($"unknown kind {kind}"),
        };

        await using var app = await _CreateAppAsync(handlerSetup: _ => { }, endpoint: endpoint);
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then - body must never echo the exception message
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().NotContain(sentinel);
    }

    // A client that takes no JSON gets no problem body, but it must still learn what happened from the status.
    [Theory]
    [InlineData("not_found", 404)]
    [InlineData("forbidden", 403)]
    [InlineData("conflict", 409)]
    [InlineData("rate_limited", 429)]
    [InlineData("unavailable", 503)]
    public async Task should_keep_the_status_of_a_thrown_error_for_a_client_that_takes_no_json(string kind, int status)
    {
        // given
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () =>
                throw kind switch
                {
                    "not_found" => Error.NotFound("order:not_found", "The order does not exist."),
                    "forbidden" => Error.Forbidden("Only owners can edit"),
                    "conflict" => Error.Conflict("Email already exists"),
                    "rate_limited" => Error.RateLimited(TimeSpan.FromSeconds(30)),
                    "unavailable" => Error.Unavailable(),
                    _ => new InvalidOperationException($"unknown kind {kind}"),
                }
        );
        using var client = _CreateClient(app);
        client.DefaultRequestHeaders.Accept.ParseAdd("text/csv");

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        ((int)response.StatusCode).Should().Be(status);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().BeEmpty();
        (response.Headers.RetryAfter?.Delta)
            .Should()
            .Be(status == StatusCodes.Status429TooManyRequests ? TimeSpan.FromSeconds(30) : null);
    }

    // An error page keeps the last word for a browser, and its own status when it sets one.
    [Fact]
    public async Task should_let_the_error_page_answer_a_thrown_error_for_a_client_that_takes_no_json()
    {
        // given
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();

        await using var app = builder.Build();
        app.UseExceptionHandler("/error");
        app.MapGet("/error", () => Results.Content("<h1>Not here</h1>", MediaTypeNames.Text.Html));
        app.MapGet("/throw", (Action)(() => throw Error.NotFound("order:not_found", "The order does not exist.")));
        await app.StartAsync(AbortToken);
        using var client = _CreateClient(app);
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("<h1>Not here</h1>");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task should_map_oversized_body_bad_http_request_exception_to_normalized_413()
    {
        // given - the exception Kestrel throws when a body read runs past MaxRequestBodySize
        const string sentinel = "LEAKED-BODY-LIMIT";
        await using var app = await _CreateAppAsync(
            handlerSetup: _ => { },
            endpoint: () => throw new BadHttpRequestException(sentinel, StatusCodes.Status413PayloadTooLarge)
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        json.Should().NotContain(sentinel);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(413);
        root.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.PayloadTooLarge);
        root.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.PayloadTooLarge);
        root.GetProperty("detail").GetString().Should().Be(ApiMessagesText.Problem.PayloadTooLarge());
    }

    [Fact]
    public async Task should_map_missing_tenant_context_exception_thrown_from_mvc_controller_to_normalized_403()
    {
        // given - same global handler reaches MVC controllers as well as Minimal-API endpoints
        await using var app = await _CreateMvcAppAsync();

        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/mvc/throw-tenancy", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var contentType = response.Content.Headers.ContentType;
        contentType.Should().NotBeNull();
        contentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(403);
        root.GetProperty("error").GetProperty("code").GetString().Should().Be(TenancyErrors.Codes.TenantRequired);
    }

    [Fact]
    public async Task should_lose_when_catch_all_registered_before_problem_details_setup()
    {
        // given - a catch-all handler registered BEFORE AddHeadlessProblemDetails wins
        // because IExceptionHandler runs in registration order. Demonstrates that consumers
        // who need their own catch-all must order their setup appropriately.
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddRouting();
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();

        // catch-all registered FIRST
        builder.Services.AddSingleton<IExceptionHandler, CatchAllHandler>();
        // tenancy handler registered SECOND via AddHeadlessProblemDetails
        builder.Services.AddHeadlessProblemDetails();

        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.MapGet("/throw", (Action)(() => throw new MissingTenantContextException()));
        await app.StartAsync(AbortToken);

        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then - catch-all wins; ordering matters as documented
        response.StatusCode.Should().Be((HttpStatusCode)599);
        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().Contain("CATCH_ALL_MARKER");
    }

    // OCE -> 499 is exercised at the unit level (HeadlessApiExceptionHandlerTests). An end-to-end
    // assertion is unreliable: the only realistic way to fire RequestAborted server-side is to call
    // HttpContext.Abort(), which severs the TCP connection — so the client cannot observe the 499.
    // The 499 status is recorded for server-side logging/metrics only, never delivered on the wire.

    private async Task<WebApplication> _CreateAppAsync(Action<IServiceCollection> handlerSetup, Action endpoint)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddRouting();
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();
        handlerSetup(builder.Services);

        var app = builder.Build();

        app.UseExceptionHandler();
        app.MapGet("/throw", () =>
        {
            endpoint();
            return Results.Ok();
        });

        await app.StartAsync(AbortToken);
        return app;
    }

    private async Task<WebApplication> _CreateMvcAppAsync(Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        builder.Services.AddRouting();
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();
        builder.Services.AddControllers().AddApplicationPart(typeof(TenancyThrowingController).Assembly);
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseExceptionHandler();
        app.MapControllers();
        await app.StartAsync(AbortToken);
        return app;
    }

    // What Npgsql throws when a command exceeds its timeout.
    internal static Exception DatabaseTimeout()
    {
        return new Npgsql.NpgsqlException("Exception while reading from stream", new TimeoutException("timed out"));
    }

    internal static Exception MessageOnlyException(string kind)
    {
        return kind switch
        {
            "unauthenticated" => Error.Unauthenticated(),
            "forbidden" => Error.Forbidden("Only owners can edit"),
            "conflict" => Error.Conflict("Email already exists"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, message: null),
        };
    }

    private async Task _AssertDefaultCodeAsync(HttpResponseMessage response, int status, string code)
    {
        ((int)response.StatusCode).Should().Be(status);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(status);

        root.GetProperty("error").GetProperty("code").GetString().Should().Be(code);
        json.Should().NotContain("g:error");
    }

    private static HttpClient _CreateClient(WebApplication app)
    {
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    private sealed record LogEntry(LogLevel Level, EventId EventId, Exception? Exception);

    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName)
        {
            return this;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            Entries.Enqueue(new LogEntry(logLevel, eventId, exception));
        }

        public void Dispose() { }
    }

    private sealed class CatchAllHandler : IExceptionHandler
    {
        public async ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            httpContext.Response.StatusCode = 599;
            httpContext.Response.ContentType = MediaTypeNames.Text.Plain;
            await httpContext.Response.WriteAsync("CATCH_ALL_MARKER", cancellationToken);
            return true;
        }
    }
}

[Microsoft.AspNetCore.Mvc.ApiController]
[Microsoft.AspNetCore.Mvc.Route("mvc")]
public sealed class TenancyThrowingController : Microsoft.AspNetCore.Mvc.ControllerBase
{
    [Microsoft.AspNetCore.Mvc.HttpGet("throw-tenancy")]
    public Microsoft.AspNetCore.Mvc.IActionResult ThrowTenancy()
    {
        throw new MissingTenantContextException();
    }

    [Microsoft.AspNetCore.Mvc.HttpGet("throw-message-only/{kind}")]
    public Microsoft.AspNetCore.Mvc.IActionResult ThrowMessageOnly(string kind)
    {
        throw HeadlessApiExceptionHandlerEndToEndTests.MessageOnlyException(kind);
    }

    [Microsoft.AspNetCore.Mvc.HttpGet("throw-database-timeout")]
    public Microsoft.AspNetCore.Mvc.IActionResult ThrowDatabaseTimeout()
    {
        throw HeadlessApiExceptionHandlerEndToEndTests.DatabaseTimeout();
    }
}
