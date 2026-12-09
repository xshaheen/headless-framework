// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text.Json;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Api.ServiceDefaults;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The same-origin guard on a real host: the <c>RequireSameOrigin()</c> convention on Minimal API endpoints, groups,
/// and <c>MapControllers()</c>, the <c>[RequireSameOrigin]</c> MVC attribute, the <c>AllowCrossOrigin()</c> and
/// <c>[AllowCrossOrigin]</c> exemptions, and which of them decides when several apply.
/// </summary>
public sealed class SameOriginTests : TestBase
{
    private const string _Foreign = "https://evil.example";

    [Fact]
    public async Task should_pass_a_post_whose_origin_is_the_host()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application.MapPost("/write", _Ok).RequireSameOrigin()
        );
        using var client = _CreateClient(app);

        // when
        using var response = await _SendAsync(client, HttpMethod.Post, "/write", origin: _OwnOrigin(app));

        // then
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("ar")]
    [InlineData("ar-EG")]
    public async Task should_refuse_a_post_from_a_foreign_origin_with_a_localized_problem(string language)
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            application.UseRequestLocalization(options =>
                options
                    .SetDefaultCulture("en")
                    .AddSupportedCultures("en", "ar", "ar-EG")
                    .AddSupportedUICultures("en", "ar", "ar-EG")
            );
            application.MapPost("/write", _Ok).RequireSameOrigin();
        });
        using var client = _CreateClient(app);

        // when
        using var response = await _SendAsync(client, HttpMethod.Post, "/write", origin: _Foreign, language: language);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        var culture = CultureInfo.GetCultureInfo(language);
        var expected = Messages.ResourceManager.GetString("g:cross_origin_request_refused", culture);
        expected.Should().NotBeNullOrWhiteSpace();

        if (!string.Equals(language, "en", StringComparison.Ordinal))
        {
            // Read without parent fallback, so a culture missing its own string fails instead of borrowing formal Arabic.
            var own = Messages.ResourceManager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
            own.Should().NotBeNull();
            own!.GetString("g:cross_origin_request_refused").Should().Be(expected);
        }

        body.RootElement.GetProperty("error")
            .GetProperty("code")
            .GetString()
            .Should()
            .Be(GeneralErrorCodes.CrossOriginRequestRefused);
        body.RootElement.GetProperty("detail").GetString().Should().Be(expected);
    }

    [Fact]
    public async Task should_refuse_a_get_from_a_foreign_origin()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application.MapGet("/read", _Ok).RequireSameOrigin()
        );
        using var client = _CreateClient(app);

        // when
        using var response = await _SendAsync(client, HttpMethod.Get, "/read", origin: _Foreign);

        // then
        await _ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task should_refuse_a_post_the_browser_marks_cross_site_without_an_origin()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application.MapPost("/write", _Ok).RequireSameOrigin()
        );
        using var client = _CreateClient(app);

        // when
        using var response = await _SendAsync(client, HttpMethod.Post, "/write", fetchSite: "cross-site");

        // then
        await _ShouldBeRefusedAsync(response);
    }

    [Fact]
    public async Task should_pass_a_get_and_refuse_a_post_that_carry_neither_header()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            application.MapGet("/resource", _Ok).RequireSameOrigin();
            application.MapPost("/resource", _Ok).RequireSameOrigin();
        });
        using var client = _CreateClient(app);

        // when
        using var get = await _SendAsync(client, HttpMethod.Get, "/resource");
        using var post = await _SendAsync(client, HttpMethod.Post, "/resource");

        // then
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(post);
    }

    [Fact]
    public async Task should_pass_a_post_without_either_header_when_the_endpoint_allows_it()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
            application.MapPost("/write", _Ok).RequireSameOrigin(MissingOriginPolicy.Allow)
        );
        using var client = _CreateClient(app);

        // when
        using var headerless = await _SendAsync(client, HttpMethod.Post, "/write");
        using var foreign = await _SendAsync(client, HttpMethod.Post, "/write", origin: _Foreign);

        // then
        headerless.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(foreign);
    }

    [Fact]
    public async Task should_not_widen_the_guard_to_an_origin_a_cors_template_allows()
    {
        // given
        await using var app = await _CreateAppAsync(
            application =>
            {
                application.UseCors(HeadlessCorsConstants.RestrictedCors);
                application.MapPost("/write", _Ok).RequireSameOrigin();
            },
            services => services.AddHeadlessCors(options => options.AllowedOriginTemplates.Add("http://*.example.test"))
        );
        using var client = _CreateClient(app);

        // when
        using var sibling = await _SendAsync(
            client,
            HttpMethod.Post,
            "/write",
            origin: "http://app.example.test",
            host: "api.example.test"
        );
        using var own = await _SendAsync(
            client,
            HttpMethod.Post,
            "/write",
            origin: "http://api.example.test",
            host: "api.example.test"
        );

        // then
        sibling.Headers.Contains("Access-Control-Allow-Origin").Should().BeTrue("the CORS policy admits the sibling");
        await _ShouldBeRefusedAsync(sibling);
        own.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_let_the_endpoint_policy_win_over_its_group()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            var group = application.MapGroup("/group").RequireSameOrigin();
            group.MapPost("/open", _Ok).RequireSameOrigin(MissingOriginPolicy.Allow);
            group.MapPost("/strict", _Ok);
        });
        using var client = _CreateClient(app);

        // when
        using var open = await _SendAsync(client, HttpMethod.Post, "/group/open");
        using var strict = await _SendAsync(client, HttpMethod.Post, "/group/strict");

        // then
        open.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(strict);
    }

    [Fact]
    public async Task should_not_guard_an_endpoint_that_does_not_opt_in()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            application.MapPost("/write", _Ok);
            application.MapControllers();
        });
        using var client = _CreateClient(app);

        // when
        using var minimal = await _SendAsync(client, HttpMethod.Post, "/write", origin: _Foreign);
        using var mvc = await _SendAsync(client, HttpMethod.Post, "/same-origin-mvc/plain", origin: _Foreign);

        // then
        minimal.StatusCode.Should().Be(HttpStatusCode.OK);
        mvc.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_refuse_a_foreign_origin_and_pass_the_host_on_an_mvc_action_with_the_attribute()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapControllers());
        using var client = _CreateClient(app);

        // when
        using var foreign = await _SendAsync(client, HttpMethod.Post, "/same-origin-mvc/guarded", origin: _Foreign);
        using var own = await _SendAsync(client, HttpMethod.Post, "/same-origin-mvc/guarded", origin: _OwnOrigin(app));
        using var headerless = await _SendAsync(client, HttpMethod.Post, "/same-origin-mvc/guarded");

        // then
        await _ShouldBeRefusedAsync(foreign);
        own.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(headerless);
    }

    [Fact]
    public async Task should_guard_every_controller_through_the_map_controllers_convention()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapControllers().RequireSameOrigin());
        using var client = _CreateClient(app);

        // when
        using var foreign = await _SendAsync(client, HttpMethod.Post, "/same-origin-mvc/plain", origin: _Foreign);
        using var own = await _SendAsync(client, HttpMethod.Post, "/same-origin-mvc/plain", origin: _OwnOrigin(app));

        // then
        await _ShouldBeRefusedAsync(foreign);
        own.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_let_the_action_attribute_win_over_a_map_controllers_convention()
    {
        // given - the action allows headerless writes, the blanket convention does not
        await using var app = await _CreateAppAsync(application => application.MapControllers().RequireSameOrigin());
        using var client = _CreateClient(app);

        // when
        using var open = await _SendAsync(client, HttpMethod.Post, "/same-origin-mvc/open");
        using var plain = await _SendAsync(client, HttpMethod.Post, "/same-origin-mvc/plain");

        // then
        open.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(plain);
    }

    [Fact]
    public async Task should_let_the_action_attribute_win_over_its_controller_attribute()
    {
        // given - the controller allows headerless writes, one action does not
        await using var app = await _CreateAppAsync(application => application.MapControllers());
        using var client = _CreateClient(app);

        // when
        using var open = await _SendAsync(client, HttpMethod.Post, "/same-origin-open-mvc/inherited");
        using var strict = await _SendAsync(client, HttpMethod.Post, "/same-origin-open-mvc/strict");

        // then
        open.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(strict);
    }

    [Fact]
    public async Task should_pass_a_cross_site_post_to_an_endpoint_exempted_inside_a_guarded_group()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            var group = application.MapGroup("/account").RequireSameOrigin();
            group.MapPost("/callback", _Ok).AllowCrossOrigin();
            group.MapPost("/declared-callback", [AllowCrossOrigin] () => _Ok());
            // A handler that takes HttpContext and returns Task binds as a RequestDelegate, which lists no method.
            group.MapPost(
                "/raw-callback",
                [AllowCrossOrigin]
                (HttpContext context) => context.Response.WriteAsync("ok")
            );
            group.MapPost("/email", _Ok);
        });
        using var client = _CreateClient(app);

        // when
        using var callback = await _SendCrossSitePostAsync(client, "/account/callback");
        using var declared = await _SendCrossSitePostAsync(client, "/account/declared-callback");
        using var raw = await _SendCrossSitePostAsync(client, "/account/raw-callback");
        using var guarded = await _SendCrossSitePostAsync(client, "/account/email");

        // then
        callback.StatusCode.Should().Be(HttpStatusCode.OK);
        declared.StatusCode.Should().Be(HttpStatusCode.OK);
        raw.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(guarded);
    }

    [Fact]
    public async Task should_guard_an_endpoint_that_opts_back_in_inside_an_exempted_group()
    {
        // given
        await using var app = await _CreateAppAsync(application =>
        {
            var callbacks = application
                .MapGroup("/guarded")
                .RequireSameOrigin()
                .MapGroup("/callbacks")
                .AllowCrossOrigin();
            callbacks.MapPost("/open", _Ok);
            callbacks.MapPost("/strict", _Ok).RequireSameOrigin();
        });
        using var client = _CreateClient(app);

        // when
        using var open = await _SendCrossSitePostAsync(client, "/guarded/callbacks/open");
        using var strict = await _SendCrossSitePostAsync(client, "/guarded/callbacks/strict");

        // then
        open.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(strict);
    }

    [Fact]
    public async Task should_not_let_a_guard_attribute_on_a_minimal_api_handler_loosen_its_group()
    {
        // given - MVC runs [RequireSameOrigin] as a filter, so on a Minimal API handler it must not decide either
        await using var app = await _CreateAppAsync(application =>
            application
                .MapGroup("/group")
                .RequireSameOrigin()
                .MapPost("/write", [RequireSameOrigin(MissingOriginPolicy = MissingOriginPolicy.Allow)] () => _Ok())
        );
        using var client = _CreateClient(app);

        // when
        using var headerless = await _SendAsync(client, HttpMethod.Post, "/group/write");

        // then
        await _ShouldBeRefusedAsync(headerless);
    }

    [Fact]
    public async Task should_let_an_exempting_action_attribute_win_over_its_guarded_controller_and_back()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapControllers());
        using var client = _CreateClient(app);

        // when
        using var exempted = await _SendCrossSitePostAsync(client, "/same-origin-exempt-mvc/callback");
        using var guarded = await _SendCrossSitePostAsync(client, "/same-origin-exempt-mvc/guarded");
        using var open = await _SendCrossSitePostAsync(client, "/cross-origin-mvc/open");
        using var strict = await _SendCrossSitePostAsync(client, "/cross-origin-mvc/strict");

        // then
        exempted.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(guarded);
        open.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(strict);
    }

    [Fact]
    public async Task should_let_an_exempting_action_attribute_win_over_a_map_controllers_guard()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapControllers().RequireSameOrigin());
        using var client = _CreateClient(app);

        // when
        using var callback = await _SendCrossSitePostAsync(client, "/same-origin-mvc/callback");
        using var plain = await _SendCrossSitePostAsync(client, "/same-origin-mvc/plain");

        // then
        callback.StatusCode.Should().Be(HttpStatusCode.OK);
        await _ShouldBeRefusedAsync(plain);
    }

    [Fact]
    public async Task should_let_a_guard_attribute_win_over_a_map_controllers_exemption()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapControllers().AllowCrossOrigin());
        using var client = _CreateClient(app);

        // when
        using var guarded = await _SendCrossSitePostAsync(client, "/same-origin-mvc/guarded");
        using var plain = await _SendCrossSitePostAsync(client, "/same-origin-mvc/plain");

        // then
        await _ShouldBeRefusedAsync(guarded);
        plain.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_let_a_derived_controller_attribute_win_over_its_base_controller_in_both_directions()
    {
        // given - MVC lists a derived controller's attributes before its base's
        await using var app = await _CreateAppAsync(application => application.MapControllers());
        using var client = _CreateClient(app);

        // when
        using var guarded = await _SendCrossSitePostAsync(client, "/same-origin-derived-guarded/write");
        using var exempted = await _SendCrossSitePostAsync(client, "/same-origin-derived-exempted/write");

        // then
        await _ShouldBeRefusedAsync(guarded);
        exempted.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_let_an_overriding_action_attribute_win_over_the_overridden_action()
    {
        // given
        await using var app = await _CreateAppAsync(application => application.MapControllers());
        using var client = _CreateClient(app);

        // when
        using var overridden = await _SendCrossSitePostAsync(client, "/same-origin-override/callback");

        // then
        await _ShouldBeRefusedAsync(overridden);
    }

    private static IResult _Ok() => Results.Ok(new { Value = "ok" });

    // What a browser sends when a page on another site submits a form to the endpoint.
    private static Task<HttpResponseMessage> _SendCrossSitePostAsync(HttpClient client, string path)
    {
        return _SendAsync(client, HttpMethod.Post, path, origin: _Foreign, fetchSite: "cross-site");
    }

    private static string _OwnOrigin(WebApplication app) => app.Urls.Single();

    private static async Task _ShouldBeRefusedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        body.RootElement.GetProperty("error")
            .GetProperty("code")
            .GetString()
            .Should()
            .Be(GeneralErrorCodes.CrossOriginRequestRefused);
    }

    private static async Task<HttpResponseMessage> _SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string? origin = null,
        string? fetchSite = null,
        string? language = null,
        string? host = null
    )
    {
        using var request = new HttpRequestMessage(method, path);

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        if (fetchSite is not null)
        {
            request.Headers.Add("Sec-Fetch-Site", fetchSite);
        }

        if (language is not null)
        {
            request.Headers.AcceptLanguage.ParseAdd(language);
        }

        if (host is not null)
        {
            request.Headers.Host = host;
        }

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
        builder.Services.AddControllers().AddApplicationPart(typeof(SameOriginController).Assembly);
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
[Route("same-origin-mvc")]
public sealed class SameOriginController : ControllerBase
{
    [HttpPost("guarded")]
    [RequireSameOrigin]
    public IActionResult Guarded() => Ok(new { Value = "ok" });

    [HttpPost("open")]
    [RequireSameOrigin(MissingOriginPolicy = MissingOriginPolicy.Allow)]
    public IActionResult Open() => Ok(new { Value = "ok" });

    [HttpPost("plain")]
    public IActionResult Plain() => Ok(new { Value = "ok" });

    [HttpPost("callback")]
    [AllowCrossOrigin]
    public IActionResult Callback() => Ok(new { Value = "ok" });
}

[ApiController]
[Route("same-origin-exempt-mvc")]
[RequireSameOrigin]
public sealed class SameOriginExemptActionController : ControllerBase
{
    [HttpPost("callback")]
    [AllowCrossOrigin]
    public IActionResult Callback() => Ok(new { Value = "ok" });

    [HttpPost("guarded")]
    public IActionResult Guarded() => Ok(new { Value = "ok" });
}

[ApiController]
[Route("cross-origin-mvc")]
[AllowCrossOrigin]
public sealed class CrossOriginController : ControllerBase
{
    [HttpPost("open")]
    public IActionResult Open() => Ok(new { Value = "ok" });

    [HttpPost("strict")]
    [RequireSameOrigin]
    public IActionResult Strict() => Ok(new { Value = "ok" });
}

[ApiController]
[Route("same-origin-open-mvc")]
[RequireSameOrigin(MissingOriginPolicy = MissingOriginPolicy.Allow)]
public sealed class SameOriginOpenController : ControllerBase
{
    [HttpPost("inherited")]
    public IActionResult Inherited() => Ok(new { Value = "ok" });

    [HttpPost("strict")]
    [RequireSameOrigin]
    public IActionResult Strict() => Ok(new { Value = "ok" });
}

[AllowCrossOrigin]
public abstract class SameOriginExemptedBaseController : ControllerBase
{
    [HttpPost("write")]
    public IActionResult Write() => Ok(new { Value = "ok" });
}

[ApiController]
[Route("same-origin-derived-guarded")]
[RequireSameOrigin]
public sealed class SameOriginDerivedGuardedController : SameOriginExemptedBaseController;

[RequireSameOrigin]
public abstract class SameOriginGuardedBaseController : ControllerBase
{
    [HttpPost("write")]
    public IActionResult Write() => Ok(new { Value = "ok" });
}

[ApiController]
[Route("same-origin-derived-exempted")]
[AllowCrossOrigin]
public sealed class SameOriginDerivedExemptedController : SameOriginGuardedBaseController;

public abstract class SameOriginCallbackBaseController : ControllerBase
{
    [HttpPost("callback")]
    [AllowCrossOrigin]
    public virtual IActionResult Callback() => Ok(new { Value = "ok" });
}

[ApiController]
[Route("same-origin-override")]
public sealed class SameOriginOverrideController : SameOriginCallbackBaseController
{
    [RequireSameOrigin]
    public override IActionResult Callback() => Ok(new { Value = "ok" });
}
