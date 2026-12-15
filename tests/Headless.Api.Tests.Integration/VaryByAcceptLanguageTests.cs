// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using FluentValidation.Results;
using Headless;
using Headless.Api;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;

namespace Tests;

public sealed class VaryByAcceptLanguageTests : TestBase
{
    [Fact]
    public async Task should_keep_vary_origin_and_add_accept_language_once_when_minimal_api_endpoint_opts_in()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application
                .MapGet(
                    "/localized",
                    (HttpContext context) =>
                    {
                        // Assigned, not appended: the convention must survive a handler that replaces Vary.
                        context.Response.Headers.Vary = HeaderNames.Origin;
                        return Results.Ok(new { Value = "test" });
                    }
                )
                .VaryByAcceptLanguage()
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/localized", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _Count(response, HeaderNames.Origin).Should().Be(1);
        _Count(response, HeaderNames.AcceptLanguage).Should().Be(1);
    }

    [Fact]
    public async Task should_add_accept_language_once_when_group_and_endpoint_both_opt_in()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            var group = application.MapGroup("/group").VaryByAcceptLanguage();
            group.MapGet("/localized", () => Results.Ok(new { Value = "test" })).VaryByAcceptLanguage();
        });
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/group/localized", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _Count(response, HeaderNames.AcceptLanguage).Should().Be(1);
    }

    [Fact]
    public async Task should_add_accept_language_once_when_opted_in_endpoint_answers_with_a_problem()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application
                .MapGet(
                    "/localized-validation",
                    IResult () =>
                        throw new FluentValidation.ValidationException([new ValidationFailure("Name", "Required.")])
                )
                .VaryByAcceptLanguage()
        );
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/localized-validation", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        _Count(response, HeaderNames.AcceptLanguage).Should().Be(1);
    }

    [Fact]
    public async Task should_keep_vary_origin_and_add_accept_language_once_when_mvc_action_opts_in()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapControllers());
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/vary-mvc/localized", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _Count(response, HeaderNames.Origin).Should().Be(1);
        _Count(response, HeaderNames.AcceptLanguage).Should().Be(1);
    }

    [Fact]
    public async Task should_cache_one_response_per_language_when_response_caching_fronts_an_opted_in_endpoint()
    {
        // given
        await using var app = await _CreateAppAsync(
            application =>
            {
                application.UseResponseCaching();
                application
                    .MapGet(
                        "/cached",
                        (HttpContext context) =>
                        {
                            context.Response.GetTypedHeaders().CacheControl = new CacheControlHeaderValue
                            {
                                Public = true,
                                MaxAge = TimeSpan.FromMinutes(5),
                            };
                            return Results.Text(context.Request.Headers.AcceptLanguage.ToString());
                        }
                    )
                    .VaryByAcceptLanguage();
            },
            services => services.AddResponseCaching()
        );
        using var client = _CreateClient(app);

        // when
        using var arabic = await _GetAsync(client, "/cached", "ar");
        using var english = await _GetAsync(client, "/cached", "en");
        using var arabicAgain = await _GetAsync(client, "/cached", "ar");

        // then
        (await english.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be("en");
        (await arabicAgain.Content.ReadAsStringAsync(AbortToken)).Should().Be("ar");
        // An Age header marks a cache hit, so the cache was in play and still kept the languages apart.
        arabicAgain.Headers.Age.Should().NotBeNull();
        _Count(english, HeaderNames.AcceptLanguage).Should().Be(1);
    }

    [Fact]
    public async Task should_cache_one_response_per_language_when_response_caching_fronts_a_response_cache_action()
    {
        // given
        await using var app = await _CreateAppAsync(
            application =>
            {
                application.UseResponseCaching();
                application.MapControllers();
            },
            services => services.AddResponseCaching()
        );
        using var client = _CreateClient(app);

        // when
        using var arabic = await _GetAsync(client, "/vary-mvc/cached", "ar");
        using var english = await _GetAsync(client, "/vary-mvc/cached", "en");
        using var arabicAgain = await _GetAsync(client, "/vary-mvc/cached", "ar");

        // then
        (await english.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Be("en");
        (await arabicAgain.Content.ReadAsStringAsync(AbortToken)).Should().Be("ar");
        // An Age header marks a cache hit, so the cache was in play and still kept the languages apart.
        arabicAgain.Headers.Age.Should().NotBeNull();
        _Count(english, HeaderNames.AcceptLanguage).Should().Be(1);
    }

    [Fact]
    public async Task should_add_accept_language_to_every_action_when_map_controllers_opts_in()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapControllers().VaryByAcceptLanguage());
        using var client = _CreateClient(app);

        // when
        using var response = await client.GetAsync("/vary-mvc/plain", AbortToken);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _Count(response, HeaderNames.AcceptLanguage).Should().Be(1);
    }

    [Fact]
    public async Task should_not_vary_by_accept_language_when_endpoint_does_not_opt_in()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            application.MapGet("/plain", () => Results.Ok(new { Value = "test" }));
            application.MapControllers();
        });
        using var client = _CreateClient(app);

        // when
        using var minimal = await client.GetAsync("/plain", AbortToken);
        using var mvc = await client.GetAsync("/vary-mvc/plain", AbortToken);

        // then
        minimal.StatusCode.Should().Be(HttpStatusCode.OK);
        mvc.StatusCode.Should().Be(HttpStatusCode.OK);
        _Count(minimal, HeaderNames.AcceptLanguage).Should().Be(0);
        _Count(mvc, HeaderNames.AcceptLanguage).Should().Be(0);
    }

    private static int _Count(HttpResponseMessage response, string token)
    {
        return response.Headers.Vary.Count(value => value.Equals(token, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<HttpResponseMessage> _GetAsync(HttpClient client, string path, string language)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.AcceptLanguage.ParseAdd(language);
        return await client.SendAsync(request, AbortToken);
    }

    private async Task<WebApplication> _CreateAppAsync(
        Action<WebApplication> map,
        Action<IServiceCollection>? configureServices = null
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
        builder.Services.AddControllers().AddApplicationPart(typeof(VaryByAcceptLanguageController).Assembly);
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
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
}

[ApiController]
[Route("vary-mvc")]
public sealed class VaryByAcceptLanguageController : ControllerBase
{
    [HttpGet("localized")]
    [VaryByAcceptLanguage]
    public IActionResult Localized()
    {
        Response.Headers.Vary = HeaderNames.Origin;
        return Ok(new { Value = "test" });
    }

    [HttpGet("cached")]
    [ResponseCache(Duration = 60)]
    [VaryByAcceptLanguage]
    public IActionResult Cached()
    {
        return Content(Request.Headers.AcceptLanguage.ToString());
    }

    [HttpGet("plain")]
    public IActionResult Plain()
    {
        return Ok(new { Value = "test" });
    }
}
