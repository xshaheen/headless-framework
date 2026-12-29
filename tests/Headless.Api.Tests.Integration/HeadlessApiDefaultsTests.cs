// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using FluentValidation.Results;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Api.ServiceDefaults;
using Headless.Http;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class HeadlessApiDefaultsTests : TestBase
{
    [Fact]
    public async Task should_map_default_health_endpoints_and_add_no_cache_header()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application.MapGet("/data", () => Results.Ok(new { Value = "test" }))
        );
        using var client = _CreateClient(app);

        // when
        var health = await client.GetStringAsync("/health", AbortToken);
        var alive = await client.GetStringAsync("/alive", AbortToken);
        using var response = await client.GetAsync("/data", AbortToken);

        // then
        using var healthDocument = JsonDocument.Parse(health);
        healthDocument.RootElement.GetProperty("status").GetString().Should().Be("Healthy");
        healthDocument.RootElement.GetProperty("results").TryGetProperty("self", out _).Should().BeTrue();
        alive.Should().Be("Healthy");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoCache.Should().BeTrue();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
        response.Headers.CacheControl.MustRevalidate.Should().BeTrue();
    }

    [Fact]
    public async Task should_noop_when_default_endpoints_are_mapped_more_than_once()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapHeadlessEndpoints());
        using var client = _CreateClient(app);

        // when
        var health = await client.GetStringAsync("/health", AbortToken);
        var alive = await client.GetStringAsync("/alive", AbortToken);

        // then
        using var healthDocument = JsonDocument.Parse(health);
        healthDocument.RootElement.GetProperty("status").GetString().Should().Be("Healthy");
        alive.Should().Be("Healthy");
    }

    [Fact]
    public async Task should_noop_when_use_headless_is_called_more_than_once()
    {
        // given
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

        await using var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
        });
        // Second call is expected to be a no-op (idempotent).
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
        });
        app.MapHeadlessEndpoints();

        await app.StartAsync(AbortToken);

        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/health", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_refuse_forwarded_headers_after_the_cloudflare_proxy_step()
    {
        // given
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
        });
        await using var app = builder.Build();
        var properties = ((IApplicationBuilder)app).Properties;
        properties[HeadlessApiPipelineKeys.CloudflareProxyApplied] = true;

        // when
        var withForwardedHeaders = () => app.UseHeadless();
        var withoutForwardedHeaders = () => app.UseHeadless(options => options.UseForwardedHeaders = false);

        // then
        withForwardedHeaders
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*UseCloudflareProxy()*UseForwardedHeaders = false*");
        properties.Should().NotContainKey(HeadlessApiPipelineKeys.DefaultsApplied);
        withoutForwardedHeaders.Should().NotThrow();
        properties[HeadlessApiPipelineKeys.DefaultsApplied].Should().Be(true);
    }

    [Fact]
    public async Task should_not_override_explicit_cache_control_header()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            application.MapGet("/cached", (HttpContext context) =>
            {
                context.Response.Headers.CacheControl = "public,max-age=60";
                return Results.Ok(new { Value = "cached" });
            });
        });
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/cached", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.Public.Should().BeTrue();
        response.Headers.CacheControl.MaxAge.Should().Be(TimeSpan.FromSeconds(60));
        response.Headers.CacheControl.NoCache.Should().BeFalse();
    }

    [Theory]
    [InlineData("/data", HttpStatusCode.OK)]
    [InlineData("/error", HttpStatusCode.InternalServerError)]
    [InlineData("/missing", HttpStatusCode.NotFound)]
    public async Task should_add_security_headers_to_every_response_by_default(
        string path,
        HttpStatusCode expectedStatus
    )
    {
        // given - the failing endpoint proves the headers survive the exception handler clearing the response, and the
        // unmapped path that they reach the problem details the status-code rewriter writes outside the step
        await using var app = await _CreateAppAsync(application =>
        {
            application.MapGet("/data", () => Results.Ok(new { Value = "test" }));
            application.MapGet("/error", IResult () => throw new InvalidOperationException("app"));
        });
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync(path, AbortToken);

        // then
        response.StatusCode.Should().Be(expectedStatus);
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.GetValues("Referrer-Policy").Should().Equal("strict-origin-when-cross-origin");
        response.Headers.GetValues("X-Frame-Options").Should().Equal("SAMEORIGIN");
        // No default content security policy: any policy would break a dashboard or API reference page on the host.
        response.Headers.Contains("Content-Security-Policy").Should().BeFalse();
    }

    [Fact]
    public async Task should_not_add_security_headers_when_the_switch_is_off()
    {
        // given
        await using var app = await _CreateAppAsync(
            application => application.MapGet("/data", () => Results.Ok(new { Value = "test" })),
            options => options.UseSecurityHeaders = false
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/data", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains("X-Content-Type-Options").Should().BeFalse();
        response.Headers.Contains("Referrer-Policy").Should().BeFalse();
        response.Headers.Contains("X-Frame-Options").Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_a_security_header_the_endpoint_set()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application.MapGet("/framed", (HttpContext context) =>
            {
                context.Response.Headers.XFrameOptions = "DENY";
                context.Response.Headers["Referrer-Policy"] = "no-referrer";
                return Results.Ok(new { Value = "framed" });
            })
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/framed", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues("X-Frame-Options").Should().Equal("DENY");
        response.Headers.GetValues("Referrer-Policy").Should().Equal("no-referrer");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
    }

    [Fact]
    public async Task should_apply_forwarded_headers_when_explicitly_trusting_any_proxy()
    {
        // given
        await using var app = await _CreateAppAsync(
            application => application.MapGet("/origin", (HttpRequest request) => $"{request.Scheme}://{request.Host}"),
            options => options.TrustForwardedHeadersFromAnyProxy = true
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/origin");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "api.example.test");

        // when
        using var response = await client.SendAsync(request, AbortToken);
        var body = await response.Content.ReadAsStringAsync(AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Be("https://api.example.test");
    }

    [Fact]
    public async Task should_ignore_forwarded_headers_when_app_configured_known_proxies_exclude_the_caller()
    {
        // given - the test client connects from loopback, which a fresh ForwardedHeadersOptions would trust
        await using var app = await _CreateAppAsync(
            application => application.MapGet("/origin", (HttpRequest request) => $"{request.Scheme}://{request.Host}"),
            configureAppServices: services =>
                services.Configure<ForwardedHeadersOptions>(options =>
                {
                    options.KnownIPNetworks.Clear();
                    options.KnownProxies.Clear();
                    options.KnownProxies.Add(IPAddress.Parse("10.0.0.1"));
                })
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/origin");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "api.example.test");

        // when
        using var response = await client.SendAsync(request, AbortToken);
        var body = await response.Content.ReadAsStringAsync(AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Be(app.Urls.Single());
    }

    [Fact]
    public async Task should_apply_app_configured_forward_limit()
    {
        // given
        await using var app = await _CreateAppAsync(
            application =>
                application.MapGet("/client-ip", (HttpContext context) =>
                    context.Connection.RemoteIpAddress?.ToString()
                ),
            configureAppServices: services =>
                services.Configure<ForwardedHeadersOptions>(options =>
                {
                    options.KnownIPNetworks.Clear();
                    options.KnownProxies.Clear();
                    options.ForwardLimit = 2;
                })
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/client-ip");
        request.Headers.Add("X-Forwarded-For", "203.0.113.7, 198.51.100.9");

        // when
        using var response = await client.SendAsync(request, AbortToken);
        var body = await response.Content.ReadAsStringAsync(AbortToken);

        // then - the default limit of 1 would stop at the last hop, 198.51.100.9
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Be("203.0.113.7");
    }

    [Fact]
    public async Task should_let_app_configured_forwarded_headers_override_the_framework_default()
    {
        // given - the framework default also processes X-Forwarded-Proto and X-Forwarded-Host
        await using var app = await _CreateAppAsync(
            application => application.MapGet("/origin", (HttpRequest request) => $"{request.Scheme}://{request.Host}"),
            options => options.TrustForwardedHeadersFromAnyProxy = true,
            configureAppServices: services =>
                services.Configure<ForwardedHeadersOptions>(options =>
                    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
                )
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/origin");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "api.example.test");

        // when
        using var response = await client.SendAsync(request, AbortToken);
        var body = await response.Content.ReadAsStringAsync(AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Be(app.Urls.Single());
    }

    [Fact]
    public async Task should_let_app_configured_forwarded_headers_override_the_framework_default_when_configured_before_add_headless()
    {
        // given - the app configures its options before AddHeadless registers anything
        await using var app = await _CreateAppAsync(
            application => application.MapGet("/origin", (HttpRequest request) => $"{request.Scheme}://{request.Host}"),
            options => options.TrustForwardedHeadersFromAnyProxy = true,
            configureAppServicesBeforeHeadless: services =>
                services.Configure<ForwardedHeadersOptions>(options =>
                    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
                )
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/origin");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "api.example.test");

        // when
        using var response = await client.SendAsync(request, AbortToken);
        var body = await response.Content.ReadAsStringAsync(AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        body.Should().Be(app.Urls.Single());
    }

    [Fact]
    public async Task should_rewrite_bare_404_to_headless_problem_details()
    {
        // given
        await using var app = await _CreateAppAsync(_ => { });
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/missing", AbortToken);
        var body = await response.Content.ReadAsStringAsync(AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var contentType = response.Content.Headers.ContentType;
        contentType.Should().NotBeNull();
        contentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        root.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status404NotFound);
        root.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.EndpointNotFound);
        root.GetProperty("detail").GetString().Should().Contain("/missing");
    }

    [Fact]
    public async Task should_map_headless_service_defaults_and_convention_endpoints()
    {
        // given
        await using var app = await _CreateAppAsync(
            application =>
            {
                application.MapGet("/data", () => Results.Ok(new { Value = "test" }));
                application.MapGet("/origin", (HttpRequest request) => $"{request.Scheme}://{request.Host}");
            },
            options => options.TrustForwardedHeadersFromAnyProxy = true
        );
        using var client = _CreateClient(app);
        using var originRequest = new HttpRequestMessage(HttpMethod.Get, "/origin");
        originRequest.Headers.Add("X-Forwarded-Proto", "https");
        originRequest.Headers.Add("X-Forwarded-Host", "api.example.test");

        // when
        var health = await client.GetStringAsync("/health", AbortToken);
        var alive = await client.GetStringAsync("/alive", AbortToken);
        using var data = await client.GetAsync("/data", AbortToken);
        using var origin = await client.SendAsync(originRequest, AbortToken);
        var originBody = await origin.Content.ReadAsStringAsync(AbortToken);
        using var openApi = await client.GetAsync("/openapi/v1.json", AbortToken);

        // then
        using var healthDocument = JsonDocument.Parse(health);
        healthDocument.RootElement.GetProperty("status").GetString().Should().Be("Healthy");
        healthDocument.RootElement.GetProperty("results").TryGetProperty("self", out _).Should().BeTrue();
        alive.Should().Be("Healthy");
        data.StatusCode.Should().Be(HttpStatusCode.OK);
        data.Headers.CacheControl.Should().NotBeNull();
        data.Headers.CacheControl!.NoCache.Should().BeTrue();
        data.Headers.CacheControl.NoStore.Should().BeTrue();
        data.Headers.CacheControl.MustRevalidate.Should().BeTrue();
        origin.StatusCode.Should().Be(HttpStatusCode.OK);
        originBody.Should().Be("https://api.example.test");
        openApi.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_fail_start_when_use_headless_is_not_applied()
    {
        // given
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
        });
        await using var app = builder.Build();

        // when
        var act = () => app.StartAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*UseHeadless*");
    }

    [Fact]
    public async Task should_fail_start_when_map_headless_endpoints_is_not_applied()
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

        await using var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
        });

        var act = () => app.StartAsync(AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*MapHeadlessEndpoints*");
    }

    [Fact]
    public async Task should_not_map_openapi_document_when_openapi_is_disabled()
    {
        await using var app = await _CreateAppAsync(
            application =>
            {
                application.MapGet("/data", () => Results.Ok());
            },
            configureServices: options => options.OpenApi.Enabled = false
        );
        using var client = _CreateClient(app);

        using var openApi = await client.GetAsync("/openapi/v1.json", AbortToken);
        using var data = await client.GetAsync("/data", AbortToken);

        openApi.StatusCode.Should().Be(HttpStatusCode.NotFound);
        data.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(EnvironmentNames.Test, HttpStatusCode.OK)]
    [InlineData(EnvironmentNames.Development, HttpStatusCode.OK)]
    [InlineData(EnvironmentNames.Production, HttpStatusCode.TemporaryRedirect)]
    public async Task should_redirect_to_https_only_outside_development_and_test(
        string environmentName,
        HttpStatusCode expectedStatus
    )
    {
        // given - an explicit HTTPS port, so the redirection middleware would redirect whenever it runs
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environmentName });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
        });
        builder.Services.AddAuthentication();
        builder.Services.AddHttpsRedirection(options => options.HttpsPort = 443);

        await using var app = builder.Build();
        app.UseHeadless();
        app.MapHeadlessEndpoints();
        app.MapGet("/data", () => Results.Ok());
        await app.StartAsync(AbortToken);

        using var handler = new HttpClientHandler { AllowAutoRedirect = false, CheckCertificateRevocationList = true };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()) };

        // when
        using var response = await client.GetAsync("/data", AbortToken);

        // then
        response.StatusCode.Should().Be(expectedStatus);
    }

    [Fact]
    public async Task should_handle_exception_thrown_by_application_middleware_added_after_use_headless()
    {
        // given - UseHeadless is the outer block, so middleware the app adds after it runs inside the exception handler
        await using var app = await _CreateAppAsync(application =>
        {
            application.Use((HttpContext _, RequestDelegate _) => throw new InvalidOperationException("app"));
            application.MapGet("/data", () => Results.Ok());
        });
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/data", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        response.Content.Headers.ContentType!.MediaType.Should().Be(ContentTypes.Applications.ProblemJson);
    }

    // The status rewriter wraps the exception handler here. A body it built from the bare status would describe another
    // failure, such as a missing endpoint for a missing order.
    [Theory]
    [InlineData("not_found", 404)]
    [InlineData("forbidden", 403)]
    [InlineData("conflict", 409)]
    [InlineData("rate_limited", 429)]
    [InlineData("unavailable", 503)]
    public async Task should_answer_a_thrown_error_without_a_body_for_a_client_that_takes_no_json(
        string kind,
        int status
    )
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application.MapGet(
                "/throw",
                (Action)(
                    () =>
                        throw kind switch
                        {
                            "not_found" => Error.NotFound("order:not_found", "The order does not exist."),
                            "forbidden" => Error.Forbidden("Only owners can edit"),
                            "conflict" => Error.Conflict("order:closed", "The order is closed."),
                            "rate_limited" => Error.RateLimited(TimeSpan.FromSeconds(30)),
                            "unavailable" => Error.Unavailable(),
                            _ => new InvalidOperationException($"unknown kind {kind}"),
                        }
                )
            )
        );
        using var client = _CreateClient(app);
        client.DefaultRequestHeaders.Accept.ParseAdd("text/html");

        // when
        using var response = await client.GetAsync("/throw", AbortToken);

        // then
        ((int)response.StatusCode).Should().Be(status);
        response.Content.Headers.ContentType.Should().BeNull();
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().BeEmpty();
        (response.Headers.RetryAfter?.Delta)
            .Should()
            .Be(status == StatusCodes.Status429TooManyRequests ? TimeSpan.FromSeconds(30) : null);
    }

    [Theory]
    [InlineData(false, "ar", "en|ar")]
    [InlineData(true, "ar", "ar-EG|ar")]
    [InlineData(true, "AR-sa", "ar-EG|ar")]
    [InlineData(true, "fr-CA, ar;q=0.5", "fr-CA|fr-CA")]
    [InlineData(true, "de, ar;q=0.5", "ar-EG|ar")]
    [InlineData(true, "de", "en|en")]
    [InlineData(true, null, "en|en")]
    public async Task should_map_the_language_to_formatting_and_ui_cultures_only_when_configured(
        bool mapArabic,
        string? acceptLanguage,
        string expectedCultures
    )
    {
        // The native provider can fall back to a parent, but cannot infer the region for a neutral language.
        await using var app = await _CreateAppAsync(application =>
        {
            _UseRegionalLocalization(application, mapArabic);
            application.MapGet("/cultures", () =>
                $"{CultureInfo.CurrentCulture.Name}|{CultureInfo.CurrentUICulture.Name}"
            );
        });
        using var client = _CreateClient(app);
        if (acceptLanguage is not null)
        {
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(acceptLanguage);
        }

        var cultures = await client.GetStringAsync("/cultures", AbortToken);

        cultures.Should().Be(expectedCultures);
    }

    [Theory]
    [InlineData("/culture-probe")]
    [InlineData("/culture-probe-mvc")]
    public async Task should_write_problem_details_in_the_mapped_ui_culture_after_localization_has_unwound(string path)
    {
        await using var app = await _CreateAppAsync(
            application =>
            {
                _UseRegionalLocalization(application, mapArabic: true);
                application.MapGet("/culture-probe", IResult () => throw new CultureProbeException());
                application.MapControllers();
            },
            configureAppServices: services =>
                services.AddControllers().AddApplicationPart(typeof(CultureProbeController).Assembly)
        );
        using var client = _CreateClient(app);
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ar-SA");

        using var response = await client.GetAsync(path, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("detail")
            .GetString()
            .Should()
            .Be(ApiMessagesText.Problem.InternalError(CultureInfo.GetCultureInfo("ar")));
    }

    [Theory]
    [InlineData("/validation", HttpStatusCode.UnprocessableEntity, "problem:unprocessable_entity")]
    [InlineData("/unknown-error", HttpStatusCode.InternalServerError, "problem:internal_error")]
    [InlineData("/unauthorized", HttpStatusCode.Unauthorized, "problem:unauthorized")]
    public async Task should_write_problem_details_in_the_request_culture_after_localization_has_unwound(
        string path,
        HttpStatusCode expectedStatus,
        string detailKey
    )
    {
        // given - localization is added after UseHeadless, so the exception or bare status reaches the
        // exception handler and the status-code rewriter after the request culture has been restored
        await using var app = await _CreateAppAsync(application =>
        {
            _UseEnglishAndArabicLocalization(application);
            application.MapGet("/validation", IResult () =>
                throw new FluentValidation.ValidationException([new ValidationFailure("Name", "Name is required.")])
            );
            application.MapGet("/unknown-error", IResult () => throw new InvalidOperationException("app"));
            application.MapGet("/unauthorized", () => Results.Unauthorized());
        });
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.AcceptLanguage.ParseAdd("ar");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(expectedStatus);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var arabic = CultureInfo.GetCultureInfo("ar");
        var expectedDetail = detailKey switch
        {
            "problem:unprocessable_entity" => ApiMessagesText.Problem.UnprocessableEntity(arabic),
            "problem:internal_error" => ApiMessagesText.Problem.InternalError(arabic),
            "problem:unauthorized" => ApiMessagesText.Problem.Unauthorized(arabic),
            _ => throw new ArgumentOutOfRangeException(nameof(detailKey), detailKey, message: null),
        };
        body.RootElement.GetProperty("detail").GetString().Should().Be(expectedDetail);
    }

    [Theory]
    [InlineData("/culture-probe", true, "ar", "ar")]
    [InlineData("/culture-probe", false, "ar", "ar")]
    [InlineData("/culture-probe", false, null, "en")]
    [InlineData("/culture-probe-mvc", true, "ar", "ar")]
    [InlineData("/culture-probe-mvc", false, "ar", "ar")]
    [InlineData("/culture-probe-mvc", false, null, "en")]
    public async Task should_run_an_app_exception_handler_in_the_request_culture(
        string path,
        bool registeredBeforeHeadless,
        string? acceptLanguage,
        string expectedCulture
    )
    {
        // given - the probe throws from a Minimal API endpoint or an MVC action; the app's handler is a peer of the
        // framework's, registered on either side of AddHeadless, and localization runs inside UseHeadless, so its
        // culture has unwound by the time the handlers run
        Action<IServiceCollection> addProbe = static services =>
            services.AddExceptionHandler<CultureProbeExceptionHandler>();
        await using var app = await _CreateAppAsync(
            application =>
            {
                _UseEnglishAndArabicLocalization(application);
                application.MapGet("/culture-probe", IResult () => throw new CultureProbeException());
                application.MapControllers();
            },
            configureAppServices: services =>
            {
                services.AddControllers().AddApplicationPart(typeof(CultureProbeController).Assembly);

                if (!registeredBeforeHeadless)
                {
                    addProbe(services);
                }
            },
            configureAppServicesBeforeHeadless: registeredBeforeHeadless ? addProbe : null
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, path);

        if (acceptLanguage is not null)
        {
            request.Headers.AcceptLanguage.ParseAdd(acceptLanguage);
        }

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(expectedCulture);
    }

    [Fact]
    public async Task should_restore_the_culture_after_an_app_exception_handler_throws()
    {
        // given - a startup filter puts a middleware outside UseHeadless, so it sees the culture both before the
        // exception handler runs and after the handler's failure has propagated back out
        await using var app = await _CreateAppAsync(
            application =>
            {
                _UseEnglishAndArabicLocalization(application);
                application.MapGet("/culture-probe", IResult () => throw new CultureProbeException());
            },
            configureAppServices: services =>
            {
                services.AddExceptionHandler<ThrowingCultureProbeExceptionHandler>();
                services.AddSingleton<IStartupFilter, CultureAroundPipelineStartupFilter>();
            }
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/culture-probe");
        request.Headers.AcceptLanguage.ParseAdd("ar");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then - the failing handler ran in Arabic, and the code outside it is back on the culture it started with
        var cultures = (await response.Content.ReadAsStringAsync(AbortToken)).Split('|');
        cultures.Should().HaveCount(3);
        cultures[1].Should().Be("ar");
        cultures[2].Should().Be(cultures[0]);
        cultures[0].Should().NotBe("ar");
    }

    [Fact]
    public async Task should_restore_the_culture_after_an_app_exception_handler_handles_the_exception()
    {
        // given - the same outer middleware, around a handler that handles the exception without writing, so the
        // middleware can still report what it saw
        await using var app = await _CreateAppAsync(
            application =>
            {
                _UseEnglishAndArabicLocalization(application);
                application.MapGet("/culture-probe", IResult () => throw new CultureProbeException());
            },
            configureAppServices: services =>
            {
                services.AddExceptionHandler<RecordingCultureProbeExceptionHandler>();
                services.AddSingleton<IStartupFilter, CultureAroundPipelineStartupFilter>();
            }
        );
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/culture-probe");
        request.Headers.AcceptLanguage.ParseAdd("ar");

        // when
        using var response = await client.SendAsync(request, AbortToken);

        // then - the handler ran in Arabic, and the code outside the exception handler is back on its own culture
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var cultures = (await response.Content.ReadAsStringAsync(AbortToken)).Split('|');
        cultures.Should().HaveCount(3);
        cultures[1].Should().Be("ar");
        cultures[2].Should().Be(cultures[0]);
        cultures[0].Should().NotBe("ar");
    }

    [Fact]
    public async Task should_report_the_app_exception_handler_type_in_the_exceptions_metric()
    {
        // given - a listener scoped to this app's meter factory, so parallel tests' apps do not reach it
        await using var app = await _CreateAppAsync(
            application =>
            {
                _UseEnglishAndArabicLocalization(application);
                application.MapGet("/culture-probe", IResult () => throw new CultureProbeException());
            },
            configureAppServices: static services => services.AddExceptionHandler<CultureProbeExceptionHandler>()
        );
        var meterFactory = app.Services.GetRequiredService<IMeterFactory>();
        var handlerTypes = new ConcurrentQueue<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                instrument.Meter.Scope == meterFactory
                && string.Equals(instrument.Name, "aspnetcore.diagnostics.exceptions", StringComparison.Ordinal)
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, _, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, "aspnetcore.diagnostics.handler.type", StringComparison.Ordinal))
                    {
                        handlerTypes.Enqueue(tag.Value as string);
                    }
                }
            }
        );
        listener.Start();
        using var client = _CreateClient(app);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/culture-probe");
        request.Headers.AcceptLanguage.ParseAdd("ar");

        // when - the middleware records the measurement before the pipeline completes, so before the response ends
        using var response = await client.SendAsync(request, AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        handlerTypes.Should().Equal(typeof(CultureProbeExceptionHandler).FullName);
    }

    private static void _UseRegionalLocalization(WebApplication application, bool mapArabic)
    {
        application.UseRequestLocalization(options =>
        {
            options
                .SetDefaultCulture("en")
                .AddSupportedCultures("en", "ar-EG", "fr-CA")
                .AddSupportedUICultures("en", "ar", "fr-CA");
            // Only the mapping can turn ar-SA into ar, so parent fallback cannot mask a missing UI mapping.
            options.FallBackToParentUICultures = false;
            if (mapArabic)
            {
                options.RequestCultureProviders =
                [
                    new MappedAcceptLanguageHeaderRequestCultureProvider(
                        new Dictionary<string, RequestCulture>(StringComparer.Ordinal) { ["ar"] = new("ar-EG", "ar") }
                    ),
                ];
            }
        });
    }

    private static void _UseEnglishAndArabicLocalization(WebApplication application)
    {
        application.UseRequestLocalization(options =>
            options.SetDefaultCulture("en").AddSupportedCultures("en", "ar").AddSupportedUICultures("en", "ar")
        );
    }

    private async Task<WebApplication> _CreateAppAsync(
        Action<WebApplication> map,
        Action<HeadlessApiDefaultsOptions>? configure = null,
        Action<HeadlessServiceDefaultsOptions>? configureServices = null,
        Action<IServiceCollection>? configureAppServices = null,
        Action<IServiceCollection>? configureAppServicesBeforeHeadless = null
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        configureAppServicesBeforeHeadless?.Invoke(builder.Services);
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
            configureServices?.Invoke(options);
        });
        builder.Services.AddAuthentication();
        configureAppServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
            configure?.Invoke(options);
        });
        app.MapHeadlessEndpoints();
        map(app);

        await app.StartAsync(AbortToken);
        return app;
    }

    private static HttpClient _CreateClient(WebApplication app)
    {
        return new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    private const string _SeenCultureKey = "culture-probe:seen";

    /// <summary>Answers the probe with the UI culture it ran under.</summary>
    private sealed class CultureProbeExceptionHandler : IExceptionHandler
    {
        public async ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            if (exception is not CultureProbeException)
            {
                return false;
            }

            httpContext.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
            await httpContext.Response.WriteAsync(CultureInfo.CurrentUICulture.Name, cancellationToken);
            return true;
        }
    }

    /// <summary>Records the UI culture it ran under, then fails.</summary>
    private sealed class ThrowingCultureProbeExceptionHandler : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            httpContext.Items[_SeenCultureKey] = CultureInfo.CurrentUICulture.Name;
            throw new InvalidOperationException("The app's exception handler failed.");
        }
    }

    /// <summary>Records the UI culture it ran under and handles the exception without writing a body.</summary>
    private sealed class RecordingCultureProbeExceptionHandler : IExceptionHandler
    {
        public ValueTask<bool> TryHandleAsync(
            HttpContext httpContext,
            Exception exception,
            CancellationToken cancellationToken
        )
        {
            httpContext.Items[_SeenCultureKey] = CultureInfo.CurrentUICulture.Name;

            // A success status keeps status-code pages from writing a problem body before the outer middleware.
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            return ValueTask.FromResult(true);
        }
    }

    /// <summary>
    /// Writes <c>before|seen|after</c>: the UI culture outside the pipeline before and after it ran, and the one the
    /// app's handler recorded.
    /// </summary>
    private sealed class CultureAroundPipelineStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return builder =>
            {
                builder.Use(
                    async (context, inner) =>
                    {
                        var before = CultureInfo.CurrentUICulture.Name;

                        try
                        {
                            await inner(context);
                        }
                        catch (CultureProbeException)
                        {
                            // The exception handler rethrows the original exception when a handler fails.
                            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        }

                        var seen = context.Items[_SeenCultureKey] as string;
                        await context.Response.WriteAsync(
                            $"{before}|{seen}|{CultureInfo.CurrentUICulture.Name}",
                            context.RequestAborted
                        );
                    }
                );
                next(builder);
            };
        }
    }
}

internal sealed class CultureProbeException() : Exception("culture probe");

[ApiController]
[Route("culture-probe-mvc")]
public sealed class CultureProbeController : ControllerBase
{
    [HttpGet]
    public IActionResult Get() => throw new CultureProbeException();
}
