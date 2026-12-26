// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Headless.Api;
using Headless.Dashboard;
using Headless.Serializer;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

#pragma warning disable ASP0022 // The conflicting routes are the subject of these tests.
#pragma warning disable ASP0018 // No handler reads its route parameter, because only the route matters here.

// Each test also sends the request, so routing itself confirms what the assertion says about the pair.
public sealed class EndpointClashTests : TestBase
{
    [Fact]
    public async Task should_report_routes_that_differ_by_parameter_name()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a/{id}", (string id) => id);
            app.MapGet("/a/{key}", (string key) => key);
        });

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "/a/5");
        _Failure(app)
            .Should()
            .Contain("1 set(s) of endpoints that take the same request")
            .And.Contain("GET /a/{id}; GET /a/{key}");
    }

    [Theory]
    [InlineData("/a/{id}", "/a/{key?}", "/a/5")]
    [InlineData("/a/{id}", "/a/{id=7}", "/a/5")]
    [InlineData("/Orders", "/orders", "/orders")]
    [InlineData("/files/{name}.{ext}", "/files/{file}.{type}", "/files/a.b")]
    [InlineData("/a/{id:int:min(1)}", "/a/{key:min(1):int}", "/a/5")]
    [InlineData("/all/{*path}", "/all/{**rest}", "/all/a/b")]
    [InlineData("/a/{id:int}", "/a/{key:INT}", "/a/5")]
    [InlineData("/a/{id:int}", "/a/{key:int:int}", "/a/5")]
    public async Task should_report_routes_that_match_the_same_path(string first, string second, string path)
    {
        await using var app = await _StartAsync(app =>
        {
            app.MapGet(first, static () => "first");
            app.MapGet(second, static () => "second");
        });

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, path);
        _Failure(app).Should().Contain($"GET {first}").And.Contain($"GET {second}");
    }

    [Theory]
    [InlineData("/a/{id:int}", "/a/{key}", "/a/5")]
    [InlineData("/a/{id:int}", "/a/{id:guid}", "/a/5")]
    [InlineData("/a/{id}", "/a/{*rest}", "/a/5")]
    [InlineData("/a/{id}", "/a/new", "/a/new")]
    [InlineData("/a/{id}", "/b/{id}", "/a/5")]
    [InlineData("/a/{id:regex(^\\d$)}", "/a/{id:regex(^\\D$)}", "/a/5")]
    public async Task should_pass_routes_that_routing_tells_apart(string first, string second, string path)
    {
        await using var app = await _StartAsync(app =>
        {
            app.MapGet(first, static () => "first");
            app.MapGet(second, static () => "second");
        });

        await _ShouldAnswerAsync(app, HttpMethod.Get, path);
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_name_the_handlers_of_a_route_mapped_twice()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapPost("/orders", _Create);
            app.MapPost("/orders", _Import);
        });

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Post, "/orders");
        _Failure(app).Should().Contain("POST /orders (_Create); POST /orders (_Import)");
    }

    [Fact]
    public async Task should_report_endpoints_that_share_one_of_their_verbs()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapMethods("/a", ["GET", "POST"], static () => "both");
            app.MapPost("/a", static () => "post");
        });

        await _ShouldAnswerAsync(app, HttpMethod.Get, "/a");
        await _ShouldBeAmbiguousAsync(app, HttpMethod.Post, "/a");
        _Failure(app).Should().Contain("GET,POST /a").And.Contain("POST /a");
    }

    [Fact]
    public async Task should_report_three_clashing_endpoints_once()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a/{x}", static () => "x");
            app.MapGet("/a/{y}", static () => "y");
            app.MapGet("/a/{z}", static () => "z");
        });

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "/a/5");
        _Failure(app).Should().Contain("1 set(s)").And.Contain("GET /a/{x}; GET /a/{y}; GET /a/{z}");
    }

    [Fact]
    public async Task should_report_each_pair_when_the_outer_two_do_not_clash()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a", static () => "get");
            app.MapMethods("/a", ["GET", "POST"], static () => "both");
            app.MapPost("/a", static () => "post");
        });

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "/a");
        await _ShouldBeAmbiguousAsync(app, HttpMethod.Post, "/a");
        _Failure(app)
            .Should()
            .Contain("2 set(s)")
            .And.Contain("GET /a; GET,POST /a")
            .And.Contain("GET,POST /a; POST /a");
    }

    [Fact]
    public async Task should_pass_one_route_with_different_verbs()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a", static () => "get");
            app.MapPost("/a", static () => "post");
            app.Map("/a", static () => "any");
        });

        await _ShouldAnswerAsync(app, HttpMethod.Get, "/a", "get");
        await _ShouldAnswerAsync(app, HttpMethod.Post, "/a", "post");
        await _ShouldAnswerAsync(app, HttpMethod.Put, "/a", "any");
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_pass_one_route_with_different_orders()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a", static () => "first").WithOrder(1);
            app.MapGet("/a", static () => "second").WithOrder(2);
        });

        await _ShouldAnswerAsync(app, HttpMethod.Get, "/a", "first");
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_pass_one_route_on_two_hosts()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a", static () => "one").RequireHost("one.test");
            app.MapGet("/a", static () => "two").RequireHost("two.test");
        });

        await _ShouldAnswerAsync(app, HttpMethod.Get, "http://one.test/a", "one");
        await _ShouldAnswerAsync(app, HttpMethod.Get, "http://two.test/a", "two");
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_report_one_route_on_one_host()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a", static () => "one").RequireHost("one.test");
            app.MapGet("/a", static () => "two").RequireHost("one.test");
        });

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "http://one.test/a");
        _Failure(app).Should().Contain("GET /a; GET /a");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_pass_a_json_and_a_form_variant_of_one_route(bool headless)
    {
        await using var app = await _StartAsync(
            static app =>
            {
                app.MapPost("/a", static () => "json").Accepts<Order>("application/json");
                app.MapPost("/a", static () => "form").Accepts<Order>("application/x-www-form-urlencoded");
            },
            headless ? _AddHeadless : null
        );
        using var json = new StringContent("{}", Encoding.UTF8, "application/json");
        using var form = new FormUrlEncodedContent([]);

        await _ShouldAnswerAsync(app, HttpMethod.Post, "/a", "json", json);
        await _ShouldAnswerAsync(app, HttpMethod.Post, "/a", "form", form);
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_report_copies_that_a_headless_policy_replaces_while_routing()
    {
        await using var app = await _StartAsync(
            static app =>
            {
                app.MapPost("/body", static (Order order) => order.Name);
                app.MapPost("/body", static (Order order) => order.Name);
                app.MapGet("/enum", static (Size size) => size.ToString());
                app.MapGet("/enum", static (Size size) => size.ToString());
                app.MapPut("/tagged", static () => "a").WithMetadata(new RequireIfMatchAttribute());
                app.MapPut("/tagged", static () => "b").WithMetadata(new RequireIfMatchAttribute());
            },
            _AddHeadless
        );
        using var json = new StringContent("""{"name":"a"}""", Encoding.UTF8, "application/json");

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Post, "/body", json);
        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "/enum?size=extra_large");
        await _ShouldBeAmbiguousAsync(app, HttpMethod.Put, "/tagged");
        _Failure(app)
            .Should()
            .Contain("3 set(s)")
            .And.Contain("POST /body; POST /body")
            .And.Contain("GET /enum; GET /enum")
            .And.Contain("PUT /tagged; PUT /tagged");
    }

    [Fact]
    public async Task should_report_a_dashboard_route_mapped_twice()
    {
        await using var app = await _StartAsync(
            static app =>
            {
                app.MapGet("/ops/runs", static () => "a").RequireDashboardAuthentication("Ops");
                app.MapGet("/ops/runs", static () => "b").RequireDashboardAuthentication("Ops");
            },
            static services =>
                services.AddDashboardAuthentication("Ops", static auth =>
                    auth.Mode = DashboardAuthenticationMode.Anonymous
                )
        );

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "/ops/runs");
        _Failure(app).Should().Contain("GET /ops/runs; GET /ops/runs");
    }

    [Fact]
    public async Task should_pass_compressed_static_assets()
    {
        using var folder = new TemporaryFolder();
        await File.WriteAllTextAsync(folder.PathOf("app.css"), "plain", AbortToken);
        await File.WriteAllTextAsync(folder.PathOf("app.css.gz"), "gzip", AbortToken);
        await File.WriteAllTextAsync(folder.PathOf("app.css.br"), "br", AbortToken);
        await File.WriteAllTextAsync(folder.PathOf("assets.json"), _Manifest, AbortToken);

        await using var app = await _StartAsync(
            app => app.MapStaticAssets(folder.PathOf("assets.json")),
            webRoot: folder.Path
        );

        using var request = new HttpRequestMessage(HttpMethod.Get, "/app.css");
        request.Headers.Add("Accept-Encoding", "gzip, br");
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        app.Services.GetRequiredService<EndpointDataSource>().Endpoints.Should().HaveCount(3);
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_report_an_mvc_action_and_a_minimal_api_endpoint()
    {
        await using var app = await _StartAsync(
            static app =>
            {
                app.MapControllers();
                app.MapGet("/plain", static () => "minimal");
            },
            controllers: [typeof(PlainController)]
        );

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "/plain");
        _Failure(app).Should().Contain("GET /plain (").And.Contain("PlainController.Get").And.Contain("; GET /plain");
    }

    [Fact]
    public async Task should_pass_actions_that_a_custom_constraint_tells_apart()
    {
        await using var app = await _StartAsync(
            static app => app.MapControllers(),
            controllers: [typeof(ConstrainedController)]
        );

        await _ShouldAnswerAsync(app, HttpMethod.Get, "/constrained?version=1", "one");
        await _ShouldAnswerAsync(app, HttpMethod.Get, "/constrained?version=2", "two");
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_pass_conventional_routes_to_two_controllers()
    {
        await using var app = await _StartAsync(
            static app => app.MapControllerRoute("default", "{controller}/{action}/{id?}"),
            controllers: [typeof(FirstController), typeof(SecondController)]
        );

        await _ShouldAnswerAsync(app, HttpMethod.Get, "/first/show/5", "first");
        await _ShouldAnswerAsync(app, HttpMethod.Get, "/second/show/5", "second");
        _ShouldPass(app);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_pass_endpoints_that_a_policy_of_the_application_tells_apart(bool alsoBuildsNodes)
    {
        await using var app = await _StartAsync(
            static app =>
            {
                app.MapGet("/a", static () => "1").WithMetadata(new VersionAttribute("1"));
                app.MapGet("/a", static () => "2").WithMetadata(new VersionAttribute("2"));
            },
            services =>
                services.AddSingleton<MatcherPolicy>(
                    alsoBuildsNodes ? new TwoPhaseVersionPolicy() : new VersionPolicy()
                )
        );

        await _ShouldAnswerAsync(app, HttpMethod.Get, "/a?version=1", "1");
        await _ShouldAnswerAsync(app, HttpMethod.Get, "/a?version=2", "2");
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_leave_copies_to_a_policy_that_chooses_by_the_request()
    {
        await using var app = await _StartAsync(
            static app =>
            {
                app.MapGet("/a", static () => "one").WithMetadata(new VersionAttribute("1"));
                app.MapGet("/a", static () => "two").WithMetadata(new VersionAttribute("1"));
            },
            static services => services.AddSingleton<MatcherPolicy>(new VersionPolicy())
        );

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "/a?version=1");
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_report_one_route_in_two_pipeline_branches_until_their_orders_differ()
    {
        await using var app = await _StartAsync(static app => _MapHealthTwice(app, order: 0));
        await using var ordered = await _StartAsync(static app => _MapHealthTwice(app, order: 1));

        foreach (var host in new[] { app, ordered })
        {
            await _ShouldAnswerAsync(host, HttpMethod.Get, "/health", "root");
            await _ShouldAnswerAsync(host, HttpMethod.Get, "/admin/health", "admin");
        }

        _Failure(app).Should().Contain("GET /health; GET /health");
        _ShouldPass(ordered);
    }

    [Fact]
    public async Task should_report_endpoints_that_share_the_empty_state_of_a_policy_of_the_application()
    {
        await using var app = await _StartAsync(
            static app =>
            {
                app.MapGet("/a", static () => "one");
                app.MapGet("/a", static () => "two");
            },
            static services => services.AddSingleton<MatcherPolicy, EmptyStatePolicy>()
        );

        await _ShouldBeAmbiguousAsync(app, HttpMethod.Get, "/a");
        _Failure(app).Should().Contain("GET /a; GET /a");
    }

    [Fact]
    public async Task should_pass_a_catch_all_with_a_required_value_beside_that_literal()
    {
        await using var app = await _StartAsync(static app =>
        {
            var pattern = RoutePatternFactory.Parse(
                "/{*path}",
                defaults: null,
                parameterPolicies: null,
                requiredValues: new { path = "foo" }
            );
            app.Map(pattern, static () => "rest");
            app.Map("/foo", static () => "literal");
        });

        await _ShouldAnswerAsync(app, HttpMethod.Get, "/foo", "literal");
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_name_the_display_name_an_endpoint_was_given()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a", static () => "one").WithDisplayName("Orders v1");
            app.MapGet("/a", static () => "two").WithDisplayName("Orders v2");
        });

        _Failure(app).Should().Contain("GET /a (Orders v1); GET /a (Orders v2)");
    }

    [Fact]
    public async Task should_leave_out_endpoints_that_do_not_take_part_in_matching()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/a", static () => "matched");
            app.MapGet("/a", static () => "hidden").WithMetadata(new SuppressMatchingMetadata());
        });

        await _ShouldAnswerAsync(app, HttpMethod.Get, "/a", "matched");
        _ShouldPass(app);
    }

    [Fact]
    public async Task should_report_a_binding_mistake_and_a_clash_in_one_failure()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/page", static ([AsParameters] Page page) => page.Size);
            app.MapGet("/a", static () => "one");
            app.MapGet("/a", static () => "two");
        });

        _Failure(app)
            .Should()
            .Contain("1 declaration(s) that do not bind as declared")
            .And.Contain("'Page.Size' has a default that never applies")
            .And.Contain("1 set(s) of endpoints")
            .And.Contain("GET /a; GET /a");
    }

    private static async Task _ShouldBeAmbiguousAsync(
        WebApplication app,
        HttpMethod method,
        string url,
        HttpContent? content = null
    )
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        var act = async () => await app.GetTestClient().SendAsync(request, AbortToken);

        // Routing's exception type is internal.
        (await act.Should().ThrowAsync<Exception>()).Which.GetType().Name.Should().Be("AmbiguousMatchException");
    }

    private static async Task _ShouldAnswerAsync(
        WebApplication app,
        HttpMethod method,
        string url,
        string? body = null,
        HttpContent? content = null
    )
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        if (body is not null)
        {
            (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be(body);
        }
    }

    private static void _ShouldPass(WebApplication app)
    {
        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

        act.Should().NotThrow();
    }

    private static string _Failure(WebApplication app)
    {
        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

        return act.Should().Throw<Exception>().Which.Message;
    }

    private static void _AddHeadless(IServiceCollection services)
    {
        services.ConfigureHeadlessMinimalApi();
        services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        services.AddHeadlessMinimalApiEntityTagConcurrency();
    }

    private static async Task<WebApplication> _StartAsync(
        Action<WebApplication> map,
        Action<IServiceCollection>? configure = null,
        string? webRoot = null,
        params Type[] controllers
    )
    {
        // Development would build and check the static assets instead of serving the files.
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = "Production", WebRootPath = webRoot }
        );
        builder.WebHost.UseTestServer();
        builder
            .Services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                manager.ApplicationParts.Clear();
                manager.FeatureProviders.Add(new ListedControllers(controllers));
            });
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    // The branch has its own routing, so each request sees one of the two endpoints.
    private static void _MapHealthTwice(WebApplication app, int order)
    {
        app.MapGet("/health", static () => "root");
        ((IApplicationBuilder)app).Map("/admin", branch =>
        {
            branch.UseRouting();
            branch.UseEndpoints(endpoints => endpoints.MapGet("/health", static () => "admin").WithOrder(order));
        });
    }

    private static string _Create() => "created";

    private static string _Import() => "imported";

    private const string _Manifest = """
        {
          "Version": 1,
          "ManifestType": "Publish",
          "Endpoints": [
            {
              "Route": "app.css",
              "AssetFile": "app.css",
              "Selectors": [],
              "ResponseHeaders": [
                { "Name": "Content-Length", "Value": "5" },
                { "Name": "Content-Type", "Value": "text/css" },
                { "Name": "ETag", "Value": "\"plain\"" },
                { "Name": "Last-Modified", "Value": "Wed, 01 Jan 2025 00:00:00 GMT" }
              ],
              "EndpointProperties": []
            },
            {
              "Route": "app.css",
              "AssetFile": "app.css.gz",
              "Selectors": [{ "Name": "Content-Encoding", "Value": "gzip", "Quality": "0.5" }],
              "ResponseHeaders": [
                { "Name": "Content-Encoding", "Value": "gzip" },
                { "Name": "Content-Length", "Value": "4" },
                { "Name": "Content-Type", "Value": "text/css" },
                { "Name": "ETag", "Value": "\"gzip\"" },
                { "Name": "Last-Modified", "Value": "Wed, 01 Jan 2025 00:00:00 GMT" }
              ],
              "EndpointProperties": []
            },
            {
              "Route": "app.css",
              "AssetFile": "app.css.br",
              "Selectors": [{ "Name": "Content-Encoding", "Value": "br", "Quality": "0.6" }],
              "ResponseHeaders": [
                { "Name": "Content-Encoding", "Value": "br" },
                { "Name": "Content-Length", "Value": "2" },
                { "Name": "Content-Type", "Value": "text/css" },
                { "Name": "ETag", "Value": "\"br\"" },
                { "Name": "Last-Modified", "Value": "Wed, 01 Jan 2025 00:00:00 GMT" }
              ],
              "EndpointProperties": []
            }
          ]
        }
        """;

    private sealed record Order(string Name);

    private enum Size
    {
        Small = 0,
        ExtraLarge = 1,
    }

    private sealed class Page
    {
        public int Size { get; init; } = 10;
    }

    private sealed class ListedControllers(Type[] types) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var type in types)
            {
                feature.Controllers.Add(type.GetTypeInfo());
            }
        }
    }

    private sealed class TemporaryFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("headless-assets-").FullName;

        public string PathOf(string file) => System.IO.Path.Combine(Path, file);

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    // MVC finds no nested controller by itself, so only the test that lists one maps it.
    public sealed class PlainController : ControllerBase
    {
        [HttpGet("/plain")]
        public string Get() => "action";
    }

    public sealed class FirstController : ControllerBase
    {
        public string Show() => "first";
    }

    public sealed class SecondController : ControllerBase
    {
        public string Show() => "second";
    }

    public sealed class ConstrainedController : ControllerBase
    {
        [HttpGet("/constrained")]
        [Version("1")]
        public string One() => "one";

        [HttpGet("/constrained")]
        [Version("2")]
        public string Two() => "two";
    }

    // Chooses by the request, as an application's own header or query policy does.
    private class VersionPolicy : MatcherPolicy, IEndpointSelectorPolicy
    {
        public override int Order => 0;

        public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) =>
            endpoints.Any(static x => x.Metadata.GetMetadata<VersionAttribute>() is not null);

        public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
        {
            for (var index = 0; index < candidates.Count; index++)
            {
                var version = candidates[index].Endpoint.Metadata.GetMetadata<VersionAttribute>()?.Version;
                candidates.SetValidity(index, httpContext.Request.Query["version"] == version);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class TwoPhaseVersionPolicy : VersionPolicy, INodeBuilderPolicy
    {
        bool INodeBuilderPolicy.AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => false;

        public IReadOnlyList<PolicyNodeEdge> GetEdges(IReadOnlyList<Endpoint> endpoints) => [new("any", endpoints)];

        public PolicyJumpTable BuildJumpTable(int exitDestination, IReadOnlyList<PolicyJumpTableEdge> edges) =>
            new SingleTable(edges[0].Destination);
    }

    private sealed class EmptyStatePolicy : MatcherPolicy, INodeBuilderPolicy
    {
        public override int Order => 0;

        public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) => true;

        public IReadOnlyList<PolicyNodeEdge> GetEdges(IReadOnlyList<Endpoint> endpoints) => [new("", endpoints)];

        public PolicyJumpTable BuildJumpTable(int exitDestination, IReadOnlyList<PolicyJumpTableEdge> edges) =>
            new SingleTable(edges[0].Destination);
    }

    private sealed class SingleTable(int destination) : PolicyJumpTable
    {
        public override int GetDestination(HttpContext httpContext) => destination;
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class VersionAttribute(string version) : Attribute, IActionConstraint
    {
        public string Version => version;

        public int Order => 0;

        public bool Accept(ActionConstraintContext context) =>
            context.RouteContext.HttpContext.Request.Query["version"] == version;
    }
}
