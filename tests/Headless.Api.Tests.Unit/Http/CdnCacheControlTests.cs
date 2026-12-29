// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Security.Claims;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Http;

/// <summary>
/// Pins when the RFC 9213 <c>CDN-Cache-Control</c> header is written, and which setting wins, on Minimal API endpoints,
/// route groups, MVC controllers and actions, and <c>MapControllers()</c> conventions.
/// </summary>
public sealed class CdnCacheControlTests : TestBase
{
    private const string _UserHeader = "X-Test-User";
    private static readonly CdnCacheControlOptions _OneMinute = new() { MaxAge = TimeSpan.FromMinutes(1) };
    private static readonly CdnCacheControlOptions _FiveMinutes = new() { MaxAge = TimeSpan.FromMinutes(5) };

    [Fact]
    public async Task should_write_the_lifetime_before_the_no_cache_fallback_fills_cache_control()
    {
        await using var app = await _StartAsync(app =>
            app.MapGet("/cached", () => "ok").WithCdnCacheControl(_OneMinute)
        );

        using var response = await app.GetTestClient().GetAsync("/cached", AbortToken);

        _CdnHeader(response).Should().Be("max-age=60");
        // The browser-facing fallback still applies: the CDN header changes only what the CDN keeps.
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Fact]
    public async Task should_write_every_lifetime_directive_in_whole_seconds()
    {
        var options = new CdnCacheControlOptions
        {
            MaxAge = TimeSpan.FromSeconds(90.7),
            StaleWhileRevalidate = TimeSpan.FromSeconds(30),
            StaleIfError = TimeSpan.FromMinutes(10),
            MustRevalidate = true,
        };
        await using var app = await _StartAsync(app => app.MapGet("/cached", () => "ok").WithCdnCacheControl(options));

        using var response = await app.GetTestClient().GetAsync("/cached", AbortToken);

        _CdnHeader(response).Should().Be("max-age=90, stale-while-revalidate=30, stale-if-error=600, must-revalidate");
    }

    [Fact]
    public async Task should_apply_a_group_setting_to_its_endpoints_and_let_an_inner_endpoint_win()
    {
        await using var app = await _StartAsync(app =>
        {
            var group = app.MapGroup("/group").WithCdnCacheControl(_OneMinute);
            group.MapGet("/inherited", () => "ok");
            group.MapGet("/longer", () => "ok").WithCdnCacheControl(_FiveMinutes);
            group.MapGet("/opted-out", () => "ok").WithNoCdnCache();
        });
        var client = app.GetTestClient();

        _CdnHeader(await client.GetAsync("/group/inherited", AbortToken)).Should().Be("max-age=60");
        _CdnHeader(await client.GetAsync("/group/longer", AbortToken)).Should().Be("max-age=300");
        _CdnHeader(await client.GetAsync("/group/opted-out", AbortToken)).Should().Be("no-store");
    }

    [Fact]
    public async Task should_answer_no_store_when_the_endpoint_sets_no_cache_headers_under_a_cached_group()
    {
        await using var app = await _StartAsync(app =>
            app.MapGroup("/group")
                .WithCdnCacheControl(_OneMinute)
                .MapGet("/secret", (HttpContext context) =>
                {
                    context.AddNoCacheHeaders();

                    return "ok";
                })
        );

        using var response = await app.GetTestClient().GetAsync("/group/secret", AbortToken);

        _CdnHeader(response).Should().Be("no-store");
    }

    [Theory]
    [InlineData("private, max-age=30")]
    [InlineData("no-store")]
    [InlineData("PRIVATE=\"Set-Cookie\"")]
    public async Task should_answer_no_store_when_the_endpoint_forbids_shared_caching(string cacheControl)
    {
        await using var app = await _StartAsync(app =>
            app.MapGet("/cached", (HttpContext context) =>
                {
                    context.Response.Headers.CacheControl = cacheControl;

                    return "ok";
                })
                .WithCdnCacheControl(_OneMinute)
        );

        using var response = await app.GetTestClient().GetAsync("/cached", AbortToken);

        _CdnHeader(response).Should().Be("no-store");
    }

    [Fact]
    public async Task should_keep_the_lifetime_when_the_endpoint_cache_control_allows_sharing()
    {
        await using var app = await _StartAsync(app =>
            app.MapGet("/cached", (HttpContext context) =>
                {
                    context.Response.Headers.CacheControl = "public, max-age=10, no-cache";

                    return "ok";
                })
                .WithCdnCacheControl(_OneMinute)
        );

        using var response = await app.GetTestClient().GetAsync("/cached", AbortToken);

        _CdnHeader(response).Should().Be("max-age=60");
    }

    [Fact]
    public async Task should_answer_no_store_when_the_response_sets_a_cookie()
    {
        await using var app = await _StartAsync(app =>
            app.MapGet("/cached", (HttpContext context) =>
                {
                    context.Response.Cookies.Append(
                        "session",
                        "value",
                        new CookieOptions { Secure = true, HttpOnly = true }
                    );

                    return "ok";
                })
                .WithCdnCacheControl(_OneMinute)
        );

        using var response = await app.GetTestClient().GetAsync("/cached", AbortToken);

        _CdnHeader(response).Should().Be("no-store");
    }

    [Fact]
    public async Task should_answer_no_store_for_a_signed_in_user_unless_the_endpoint_allows_it()
    {
        await using var app = await _StartAsync(app =>
        {
            app.MapGet("/anonymous-only", () => "ok").WithCdnCacheControl(_OneMinute);
            app.MapGet("/shared", () => "ok")
                .WithCdnCacheControl(
                    new CdnCacheControlOptions { MaxAge = TimeSpan.FromMinutes(1), AllowAuthenticated = true }
                );
        });
        var client = app.GetTestClient();

        _CdnHeader(await _GetAsUserAsync(client, "/anonymous-only")).Should().Be("no-store");
        _CdnHeader(await _GetAsUserAsync(client, "/shared")).Should().Be("max-age=60");
        _CdnHeader(await client.GetAsync("/anonymous-only", AbortToken)).Should().Be("max-age=60");
    }

    [Fact]
    public async Task should_write_nothing_for_an_unsafe_method_or_a_non_success_status()
    {
        await using var app = await _StartAsync(app =>
        {
            var group = app.MapGroup("/group").WithCdnCacheControl(_OneMinute);
            group.MapPost("/post", () => "ok");
            group.MapGet("/missing", () => Results.NotFound());
            group.MapGet("/redirect", () => Results.Redirect("/elsewhere"));
        });
        var client = app.GetTestClient();

        _CdnHeader(await client.PostAsync("/group/post", content: null, AbortToken)).Should().BeNull();
        _CdnHeader(await client.GetAsync("/group/missing", AbortToken)).Should().BeNull();
        _CdnHeader(await client.GetAsync("/group/redirect", AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_write_the_lifetime_for_a_head_request()
    {
        await using var app = await _StartAsync(app =>
            app.MapMethods("/cached", ["HEAD"], () => Results.Ok()).WithCdnCacheControl(_OneMinute)
        );

        using var request = new HttpRequestMessage(HttpMethod.Head, "/cached");
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        _CdnHeader(response).Should().Be("max-age=60");
    }

    [Fact]
    public async Task should_write_a_restrictive_directive_on_every_response()
    {
        await using var app = await _StartAsync(app =>
        {
            app.MapPost("/private", () => "ok").WithCdnCacheControl(new CdnCacheControlOptions { Private = true });
            app.MapGet("/opted-out", () => Results.NotFound()).WithNoCdnCache();
        });
        var client = app.GetTestClient();

        _CdnHeader(await client.PostAsync("/private", content: null, AbortToken)).Should().Be("private");
        _CdnHeader(await client.GetAsync("/opted-out", AbortToken)).Should().Be("no-store");
    }

    [Fact]
    public async Task should_let_a_call_during_the_request_win_over_the_endpoint_setting()
    {
        await using var app = await _StartAsync(app =>
        {
            app.MapGet("/imperative", (HttpContext context) =>
            {
                context.SetCdnCacheControl(_FiveMinutes);

                return "ok";
            });
            app.MapGet("/opted-out", (HttpContext context) =>
                {
                    context.SetNoCdnCache();

                    return "ok";
                })
                .WithCdnCacheControl(_OneMinute);
        });
        var client = app.GetTestClient();

        _CdnHeader(await client.GetAsync("/imperative", AbortToken)).Should().Be("max-age=300");
        _CdnHeader(await client.GetAsync("/opted-out", AbortToken)).Should().Be("no-store");
    }

    [Fact]
    public async Task should_write_nothing_for_an_endpoint_without_a_setting_or_options_without_a_directive()
    {
        await using var app = await _StartAsync(app =>
        {
            app.MapGet("/plain", () => "ok");
            app.MapGet("/empty", () => "ok").WithCdnCacheControl(new CdnCacheControlOptions());
        });
        var client = app.GetTestClient();

        _CdnHeader(await client.GetAsync("/plain", AbortToken)).Should().BeNull();
        _CdnHeader(await client.GetAsync("/empty", AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_replace_cdn_lifetime_with_no_store_when_inner_middleware_adds_set_cookie_on_starting()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        await using var app = builder.Build();
        app.UseNoCacheWhenMissingCacheHeaders();
        app.Use(
            (context, next) =>
            {
                context.Response.OnStarting(
                    static state =>
                    {
                        ((HttpContext)state).Response.Cookies.Append(
                            "sid",
                            "secret",
                            new CookieOptions { Secure = true, HttpOnly = true }
                        );
                        return Task.CompletedTask;
                    },
                    context
                );

                return next(context);
            }
        );
        app.MapGet("/cached", () => "ok").WithCdnCacheControl(_OneMinute);
        await app.StartAsync(AbortToken);

        using var response = await app.GetTestClient().GetAsync("/cached", AbortToken);

        _CdnHeader(response).Should().Be("no-store");
    }

    [Fact]
    public void should_reject_a_negative_lifetime()
    {
        var maxAge = () => new CdnCacheControlOptions { MaxAge = TimeSpan.FromSeconds(-1) };
        var staleWhileRevalidate = () => new CdnCacheControlOptions { StaleWhileRevalidate = TimeSpan.FromSeconds(-1) };
        var staleIfError = () => new CdnCacheControlOptions { StaleIfError = TimeSpan.FromSeconds(-1) };
        var attribute = () => new CdnCacheControlAttribute(-1);
        var attributeStale = () => new CdnCacheControlAttribute(1) { StaleIfErrorSeconds = -1 };

        maxAge.Should().Throw<ArgumentOutOfRangeException>();
        staleWhileRevalidate.Should().Throw<ArgumentOutOfRangeException>();
        staleIfError.Should().Throw<ArgumentOutOfRangeException>();
        attribute.Should().Throw<ArgumentOutOfRangeException>();
        attributeStale.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_refuse_a_call_after_the_response_started()
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());

        var act = () => context.SetCdnCacheControl(_OneMinute);

        act.Should().Throw<InvalidOperationException>().WithMessage("*CDN-Cache-Control*");
    }

    [Fact]
    public async Task should_let_an_mvc_action_attribute_win_over_its_controller()
    {
        await using var app = await _StartAsync(app => app.MapControllers(), typeof(CdnCachedController));
        var client = app.GetTestClient();

        _CdnHeader(await client.GetAsync("/mvc/cached/inherited", AbortToken)).Should().Be("max-age=60");
        _CdnHeader(await client.GetAsync("/mvc/cached/longer", AbortToken))
            .Should()
            .Be("max-age=300, stale-while-revalidate=30, stale-if-error=600, must-revalidate");
        _CdnHeader(await client.GetAsync("/mvc/cached/opted-out", AbortToken)).Should().Be("no-store");
        _CdnHeader(await _GetAsUserAsync(client, "/mvc/cached/shared")).Should().Be("max-age=60");
    }

    [Fact]
    public async Task should_let_an_mvc_attribute_win_over_a_map_controllers_convention()
    {
        await using var app = await _StartAsync(
            app => app.MapControllers().WithCdnCacheControl(_OneMinute),
            typeof(CdnPlainController)
        );
        var client = app.GetTestClient();

        _CdnHeader(await client.GetAsync("/mvc/plain/inherited", AbortToken)).Should().Be("max-age=60");
        _CdnHeader(await client.GetAsync("/mvc/plain/longer", AbortToken)).Should().Be("max-age=300");
        _CdnHeader(await client.GetAsync("/mvc/plain/opted-out", AbortToken)).Should().Be("no-store");
        _CdnHeader(await client.GetAsync("/mvc/plain/imperative", AbortToken)).Should().Be("no-store");
    }

    [Fact]
    public async Task should_let_a_map_controllers_opt_out_apply_to_actions_without_an_attribute()
    {
        await using var app = await _StartAsync(
            app => app.MapControllers().WithNoCdnCache(),
            typeof(CdnPlainController)
        );
        var client = app.GetTestClient();

        _CdnHeader(await client.GetAsync("/mvc/plain/inherited", AbortToken)).Should().Be("no-store");
        _CdnHeader(await client.GetAsync("/mvc/plain/longer", AbortToken)).Should().Be("max-age=300");
    }

    [Fact]
    public async Task should_write_no_store_when_no_cdn_cache_action_is_short_circuited_by_mvc_authorization_filter()
    {
        await using var app = await _StartAsync(app => app.MapControllers(), typeof(CdnAuthShortCircuitController));

        using var response = await app.GetTestClient().GetAsync("/mvc/auth-short-circuit/secret", AbortToken);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
        _CdnHeader(response).Should().Be("no-store");
    }

    [Fact]
    public async Task should_treat_multi_identity_principal_with_authenticated_secondary_identity_as_authenticated()
    {
        await using var app = await _StartAsync(app =>
        {
            app.Use(
                (context, next) =>
                {
                    if (context.Request.Headers.ContainsKey("X-Multi-Identity"))
                    {
                        context.User = new ClaimsPrincipal([
                            new ClaimsIdentity(),
                            new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Test"),
                        ]);
                    }

                    return next(context);
                }
            );
            app.MapGet("/multi-id", () => "ok").WithCdnCacheControl(_OneMinute);
        });

        using var request = new HttpRequestMessage(HttpMethod.Get, "/multi-id");
        request.Headers.Add("X-Multi-Identity", "1");

        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        _CdnHeader(response).Should().Be("no-store");
    }

    private static string? _CdnHeader(HttpResponseMessage response)
    {
        using (response)
        {
            return response.Headers.TryGetValues(CdnCacheControlOptions.HeaderName, out var values)
                ? string.Join(", ", values)
                : null;
        }
    }

    private static async Task<HttpResponseMessage> _GetAsUserAsync(HttpClient client, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(_UserHeader, "alice");

        return await client.SendAsync(request, AbortToken);
    }

    private static async Task<WebApplication> _StartAsync(Action<WebApplication> map, Type? controller = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        if (controller is not null)
        {
            builder
                .Services.AddControllers()
                .ConfigureApplicationPartManager(manager =>
                {
                    manager.ApplicationParts.Clear();
                    manager.FeatureProviders.Add(new SingleControllerFeature(controller));
                });
        }

        var app = builder.Build();
        // Registered before the endpoint, like UseHeadless, so its OnStarting callback runs after the endpoint's.
        app.UseNoCacheWhenMissingCacheHeaders();
        app.Use(
            (context, next) =>
            {
                if (context.Request.Headers.ContainsKey(_UserHeader))
                {
                    context.User = new ClaimsPrincipal(
                        new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Test")
                    );
                }

                return next(context);
            }
        );
        map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    private sealed class SingleControllerFeature(Type controller) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(controller.GetTypeInfo());
    }

    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }
}

[ApiController]
[Route("mvc/cached")]
[CdnCacheControl(60)]
public sealed class CdnCachedController : ControllerBase
{
    [HttpGet("inherited")]
    public string Inherited() => "ok";

    [HttpGet("longer")]
    [CdnCacheControl(300, StaleWhileRevalidateSeconds = 30, StaleIfErrorSeconds = 600, MustRevalidate = true)]
    public string Longer() => "ok";

    [HttpGet("opted-out")]
    [NoCdnCache]
    public string OptedOut() => "ok";

    [HttpGet("shared")]
    [CdnCacheControl(60, AllowAuthenticated = true)]
    public string Shared() => "ok";
}

[ApiController]
[Route("mvc/plain")]
public sealed class CdnPlainController : ControllerBase
{
    [HttpGet("inherited")]
    public string Inherited() => "ok";

    [HttpGet("longer")]
    [CdnCacheControl(300)]
    public string Longer() => "ok";

    [HttpGet("opted-out")]
    [NoCdnCache]
    public string OptedOut() => "ok";

    [HttpGet("imperative")]
    public string Imperative()
    {
        HttpContext.SetNoCdnCache();

        return "ok";
    }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ShortCircuitAuthorizationFilterAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context) =>
        context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
}

[ApiController]
[Route("mvc/auth-short-circuit")]
public sealed class CdnAuthShortCircuitController : ControllerBase
{
    [HttpGet("secret")]
    [ShortCircuitAuthorizationFilter]
    [NoCdnCache]
    public string Secret() => "ok";
}
