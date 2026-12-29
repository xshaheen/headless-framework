// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Security.Claims;
using Headless.Api;
using Headless.Cloudflare;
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

namespace Tests;

/// <summary>
/// Pins when the <c>Cloudflare-CDN-Cache-Control</c> and <c>Cache-Tag</c> headers are written, and how settings and
/// tags combine, on Minimal API endpoints and groups and on MVC controllers, actions, and <c>MapControllers()</c>.
/// </summary>
public sealed class CloudflareEdgeCacheTests : TestBase
{
    private const string _UserHeader = "X-Test-User";
    private static readonly CdnCacheControlOptions _OneMinute = new() { MaxAge = TimeSpan.FromMinutes(1) };

    [Fact]
    public async Task should_write_the_lifetime_and_the_tags_of_an_endpoint_and_its_group()
    {
        await using var app = await _StartAsync(app =>
        {
            var group = app.MapGroup("/products")
                .WithCloudflareCacheControl(_OneMinute)
                .WithCloudflareCacheTags("catalog");
            group
                .MapGet("/{id}", (HttpContext context, string id) =>
                {
                    context.AddCloudflareCacheTags($"product-{id}", "CATALOG");

                    return "ok";
                })
                .WithCloudflareCacheTags("products", "Catalog");
        });

        using var response = await app.GetTestClient().GetAsync("/products/42", AbortToken);

        _Header(response, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("max-age=60");
        // Tags add up across levels, each once whatever its case, in the order they were declared.
        _Header(response, CloudflareHeaders.CacheTag).Should().Be("catalog,products,product-42");
        // Cloudflare's header leaves the RFC 9213 header for other CDNs alone.
        _Header(response, CdnCacheControlOptions.HeaderName).Should().BeNull();
        // The edge lifetime is Cloudflare's alone: browsers still get the framework's no-store default.
        response.Headers.CacheControl!.ToString().Should().Contain("no-store");
    }

    [Fact]
    public async Task should_let_an_inner_endpoint_and_the_request_win_over_the_group()
    {
        await using var app = await _StartAsync(app =>
        {
            var group = app.MapGroup("/group").WithCloudflareCacheControl(_OneMinute);
            group.MapGet("/opted-out", () => "ok").WithNoCloudflareCache();
            group.MapGet("/imperative", (HttpContext context) =>
            {
                context.SetCloudflareCacheControl(new CdnCacheControlOptions { MaxAge = TimeSpan.FromHours(1) });

                return "ok";
            });
            group.MapGet("/imperative-no-store", (HttpContext context) =>
            {
                context.SetNoCloudflareCache();

                return "ok";
            });
        });
        var client = app.GetTestClient();

        _Header(await client.GetAsync("/group/opted-out", AbortToken), CloudflareHeaders.CloudflareCdnCacheControl)
            .Should()
            .Be("no-store");
        _Header(await client.GetAsync("/group/imperative", AbortToken), CloudflareHeaders.CloudflareCdnCacheControl)
            .Should()
            .Be("max-age=3600");
        _Header(
                await client.GetAsync("/group/imperative-no-store", AbortToken),
                CloudflareHeaders.CloudflareCdnCacheControl
            )
            .Should()
            .Be("no-store");
    }

    [Fact]
    public async Task should_write_tags_alone_on_a_shareable_response_without_a_lifetime()
    {
        await using var app = await _StartAsync(app => app.MapGet("/tagged", () => "ok").WithCloudflareCacheTags("t1"));

        using var response = await app.GetTestClient().GetAsync("/tagged", AbortToken);

        _Header(response, CloudflareHeaders.CacheTag).Should().Be("t1");
        _Header(response, CloudflareHeaders.CloudflareCdnCacheControl).Should().BeNull();
    }

    [Fact]
    public async Task should_answer_no_store_and_drop_the_tags_on_a_personal_response()
    {
        await using var app = await _StartAsync(app =>
        {
            app.MapGet("/cached", () => "ok").WithCloudflareCacheControl(_OneMinute).WithCloudflareCacheTags("t1");
            app.MapGet("/tagged", () => "ok").WithCloudflareCacheTags("t1");
        });
        var client = app.GetTestClient();

        using var cached = await _GetAsUserAsync(client, "/cached");
        using var tagged = await _GetAsUserAsync(client, "/tagged");

        _Header(cached, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("no-store");
        _Header(cached, CloudflareHeaders.CacheTag).Should().BeNull();
        _Header(tagged, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("no-store");
        _Header(tagged, CloudflareHeaders.CacheTag).Should().BeNull();
    }

    [Fact]
    public async Task should_suppress_edge_cache_and_tags_when_inner_middleware_adds_set_cookie_on_starting()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddHeadlessCloudflare(cloudflare => cloudflare.UseCloudflareProxy());

        await using var app = builder.Build();
        app.UseCloudflareProxy();
        // Session-style middleware: registers its OnStarting callback after CloudflareProxyMiddleware, so its
        // callback runs after the endpoint's edge-cache callback but before CloudflareProxyMiddleware's guard.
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
        app.MapGet("/cached", () => "ok")
            .WithCdnCacheControl(_OneMinute)
            .WithCloudflareCacheControl(_OneMinute)
            .WithCloudflareCacheTags("t1");
        app.MapGet("/tagged", () => "ok").WithCloudflareCacheTags("t1");
        await app.StartAsync(AbortToken);

        var client = app.GetTestClient();
        using var cached = await client.GetAsync("/cached", AbortToken);
        using var tagged = await client.GetAsync("/tagged", AbortToken);

        _Header(cached, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("no-store");
        _Header(cached, CdnCacheControlOptions.HeaderName).Should().Be("no-store");
        _Header(cached, CloudflareHeaders.CacheTag).Should().BeNull();
        _Header(tagged, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("no-store");
        _Header(tagged, CloudflareHeaders.CacheTag).Should().BeNull();
    }

    [Fact]
    public async Task should_write_nothing_on_an_unsafe_method_or_a_failed_response()
    {
        await using var app = await _StartAsync(app =>
        {
            app.MapPost("/cached", () => "ok").WithCloudflareCacheControl(_OneMinute).WithCloudflareCacheTags("t1");
            app.MapGet("/missing", () => Results.NotFound())
                .WithCloudflareCacheControl(_OneMinute)
                .WithCloudflareCacheTags("t1");
        });
        var client = app.GetTestClient();

        using var post = await client.PostAsync("/cached", content: null, AbortToken);
        using var missing = await client.GetAsync("/missing", AbortToken);

        _Header(post, CloudflareHeaders.CloudflareCdnCacheControl).Should().BeNull();
        _Header(post, CloudflareHeaders.CacheTag).Should().BeNull();
        _Header(missing, CloudflareHeaders.CloudflareCdnCacheControl).Should().BeNull();
        _Header(missing, CloudflareHeaders.CacheTag).Should().BeNull();
    }

    [Fact]
    public async Task should_refuse_to_cache_when_the_declared_tags_pass_the_16_kb_limit()
    {
        // 2,000 tags of 8 characters and a comma each: about 18 KB.
        var tags = Enumerable.Range(0, 2_000).Select(static i => $"tag{i:D5}").ToArray();
        await using var app = await _StartAsync(app =>
            app.MapGet("/huge", () => "ok").WithCloudflareCacheControl(_OneMinute).WithCloudflareCacheTags(tags)
        );

        using var response = await app.GetTestClient().GetAsync("/huge", AbortToken);

        _Header(response, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("no-store");
        _Header(response, CloudflareHeaders.CacheTag).Should().BeNull();
    }

    [Fact]
    public void should_throw_when_the_request_adds_tags_past_the_16_kb_limit()
    {
        var context = new DefaultHttpContext();
        context.AddCloudflareCacheTags("first");
        var tags = Enumerable.Range(0, 2_000).Select(static i => $"tag{i:D5}").ToArray();

        var add = () => context.AddCloudflareCacheTags(tags);

        add.Should().Throw<ArgumentException>().WithMessage("*16384-byte*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("a,b")]
    [InlineData("line\nbreak")]
    [InlineData("café")]
    public void should_reject_a_tag_cloudflare_or_kestrel_cannot_carry(string tag)
    {
        var convention = () => new NoopConventionBuilder().WithCloudflareCacheTags(tag);
        var attribute = () => new CloudflareCacheTagsAttribute(tag);
        var request = () => new DefaultHttpContext().AddCloudflareCacheTags(tag);

        convention.Should().Throw<ArgumentException>();
        attribute.Should().Throw<ArgumentException>();
        request.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_throw_when_the_response_has_started()
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());

        var setOptions = () => context.SetCloudflareCacheControl(_OneMinute);
        var setNoStore = () => context.SetNoCloudflareCache();
        var addTags = () => context.AddCloudflareCacheTags("t1");

        setOptions.Should().Throw<InvalidOperationException>();
        setNoStore.Should().Throw<InvalidOperationException>();
        addTags.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void should_return_no_cloudflare_data_without_the_proxy()
    {
        new DefaultHttpContext().GetCloudflareRequest().Should().BeNull();
    }

    [Fact]
    public async Task should_apply_controller_and_action_attributes_and_union_their_tags()
    {
        await using var app = await _StartAsync(app => app.MapControllers(), typeof(CfCachedController));
        var client = app.GetTestClient();

        using var inherited = await client.GetAsync("/mvc/cf/inherited", AbortToken);
        using var longer = await client.GetAsync("/mvc/cf/longer", AbortToken);
        using var optedOut = await client.GetAsync("/mvc/cf/opted-out", AbortToken);
        using var shared = await _GetAsUserAsync(client, "/mvc/cf/shared");

        _Header(inherited, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("max-age=60");
        _Header(inherited, CloudflareHeaders.CacheTag).Should().Be("mvc");
        _Header(longer, CloudflareHeaders.CloudflareCdnCacheControl)
            .Should()
            .Be("max-age=300, stale-while-revalidate=30, stale-if-error=600, must-revalidate");
        _Header(longer, CloudflareHeaders.CacheTag).Should().Be("mvc,longer,extra");
        _Header(optedOut, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("no-store");
        _Header(optedOut, CloudflareHeaders.CacheTag).Should().BeNull();
        _Header(shared, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("max-age=60");
    }

    [Fact]
    public async Task should_apply_a_map_controllers_convention_and_let_attributes_and_the_action_win()
    {
        await using var app = await _StartAsync(
            app => app.MapControllers().WithCloudflareCacheControl(_OneMinute).WithCloudflareCacheTags("api"),
            typeof(CfPlainController)
        );
        var client = app.GetTestClient();

        using var inherited = await client.GetAsync("/mvc/cf-plain/inherited", AbortToken);
        using var optedOut = await client.GetAsync("/mvc/cf-plain/opted-out", AbortToken);
        using var imperative = await client.GetAsync("/mvc/cf-plain/imperative", AbortToken);

        _Header(inherited, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("max-age=60");
        _Header(inherited, CloudflareHeaders.CacheTag).Should().Be("api");
        _Header(optedOut, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("no-store");
        _Header(imperative, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("max-age=60");
        _Header(imperative, CloudflareHeaders.CacheTag).Should().Be("api,order-7");
    }

    [Fact]
    public async Task should_write_no_store_when_authorization_filter_short_circuits_an_mvc_action_with_no_cloudflare_cache()
    {
        await using var app = await _StartAsync(app => app.MapControllers(), typeof(CfAuthShortCircuitController));

        using var response = await app.GetTestClient().GetAsync("/mvc/cf-auth-short-circuit/secret", AbortToken);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
        _Header(response, CloudflareHeaders.CloudflareCdnCacheControl).Should().Be("no-store");
    }

    [Fact]
    public void should_reject_a_negative_attribute_lifetime()
    {
        var maxAge = () => new CloudflareCacheControlAttribute(-1);
        var stale = () => new CloudflareCacheControlAttribute(60) { StaleWhileRevalidateSeconds = -1 };
        var staleIfError = () => new CloudflareCacheControlAttribute(60) { StaleIfErrorSeconds = -1 };

        maxAge.Should().Throw<ArgumentOutOfRangeException>();
        stale.Should().Throw<ArgumentOutOfRangeException>();
        staleIfError.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static string? _Header(HttpResponseMessage response, string name)
    {
        return response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : null;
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
        // The framework's browser default runs first, as UseHeadless() places it, so each test also shows the edge
        // headers leave the browser's Cache-Control alone.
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

    private sealed class NoopConventionBuilder : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention) { }
    }
}

[ApiController]
[Route("mvc/cf")]
[CloudflareCacheControl(60)]
[CloudflareCacheTags("mvc")]
public sealed class CfCachedController : ControllerBase
{
    [HttpGet("inherited")]
    public string Inherited() => "ok";

    [HttpGet("longer")]
    [CloudflareCacheControl(300, StaleWhileRevalidateSeconds = 30, StaleIfErrorSeconds = 600, MustRevalidate = true)]
    [CloudflareCacheTags("longer", "MVC")]
    [CloudflareCacheTags("extra")]
    public string Longer() => "ok";

    [HttpGet("opted-out")]
    [NoCloudflareCache]
    public string OptedOut() => "ok";

    [HttpGet("shared")]
    [CloudflareCacheControl(60, AllowAuthenticated = true)]
    public string Shared() => "ok";
}

[ApiController]
[Route("mvc/cf-plain")]
public sealed class CfPlainController : ControllerBase
{
    [HttpGet("inherited")]
    public string Inherited() => "ok";

    [HttpGet("opted-out")]
    [NoCloudflareCache]
    public string OptedOut() => "ok";

    [HttpGet("imperative")]
    public string Imperative()
    {
        HttpContext.AddCloudflareCacheTags("order-7");

        return "ok";
    }
}

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class CfShortCircuitAuthorizationFilterAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context) =>
        context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
}

[ApiController]
[Route("mvc/cf-auth-short-circuit")]
public sealed class CfAuthShortCircuitController : ControllerBase
{
    [HttpGet("secret")]
    [CfShortCircuitAuthorizationFilter]
    [NoCloudflareCache]
    public string Secret() => "ok";
}
