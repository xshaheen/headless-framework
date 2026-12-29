// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.RateLimiting;
using Headless.Api;
using Headless.Context;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests.Binding;

/// <summary>
/// Pins that middleware reading the matched endpoint runs before a request is refused for its content type, and that
/// routing still chooses between endpoints only their content type tells apart.
/// </summary>
public sealed class ContentTypeMatcherPolicyTests : TestBase
{
    [Theory]
    [InlineData("/protected/json")]
    [InlineData("/protected/form")]
    public async Task should_refuse_an_anonymous_caller_before_judging_the_content_type(string url)
    {
        await using var app = await _StartAsync();

        using var anonymous = await _PostAsync(app, url, "text/plain", "x");
        using var known = await _PostAsync(app, url, "text/plain", "x", user: "alice");

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        known.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Theory]
    [InlineData("/protected/json", "application/json", """{"name":"lamp"}""")]
    [InlineData("/protected/json", "application/json; charset=utf-8", """{"name":"lamp"}""")]
    [InlineData("/protected/form", "application/x-www-form-urlencoded", "name=lamp")]
    [InlineData("/merge-patch", "application/merge-patch+json", """{"name":"lamp"}""")]
    [InlineData("/any-json", "application/vnd.order+json", """{"name":"lamp"}""")]
    public async Task should_run_the_handler_for_a_content_type_the_endpoint_accepts(
        string url,
        string contentType,
        string body
    )
    {
        await using var app = await _StartAsync();

        using var response = await _PostAsync(app, url, contentType, body, user: "alice");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(AbortToken));
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain("lamp");
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/xml")]
    [InlineData("not a content type")]
    public async Task should_answer_the_problem_asp_net_core_answers_on_an_open_endpoint(string contentType)
    {
        await using var app = await _StartAsync();
        await using var native = await _StartAsync(headless: false);

        using var response = await _PostAsync(app, "/open", contentType, "x");
        using var expected = await _PostAsync(native, "/open", contentType, "x");

        response.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        expected.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await _ReadTitleAsync(response)).Should().Be(await _ReadTitleAsync(expected));
    }

    [Fact]
    public async Task should_let_a_request_without_a_content_type_reach_binding()
    {
        await using var app = await _StartAsync();

        using var optional = await app.GetTestClient().PostAsync("/optional", content: null, AbortToken);
        using var required = await app.GetTestClient().PostAsync("/open", content: null, AbortToken);

        (await optional.Content.ReadAsStringAsync(AbortToken)).Should().Be("\"none\"");
        required.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task should_apply_cors_and_rate_limiting_before_judging_the_content_type()
    {
        await using var app = await _StartAsync();

        using var first = await _PostAsync(app, "/limited", "text/plain", "x", origin: "https://shop.example");
        using var second = await _PostAsync(app, "/limited", "text/plain", "x", origin: "https://shop.example");

        first.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        first.Headers.GetValues("Access-Control-Allow-Origin").Should().Equal("https://shop.example");
        second.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Theory]
    [InlineData("/same/7", "application/json", """{"name":"lamp"}""", "json")]
    [InlineData("/same/7", "application/x-www-form-urlencoded", "name=lamp", "form")]
    [InlineData("/renamed/7", "application/json", """{"name":"lamp"}""", "json")]
    [InlineData("/renamed/7", "application/x-www-form-urlencoded", "name=lamp", "form")]
    [InlineData("/controller", "application/json", """{"name":"lamp"}""", "mvc json")]
    [InlineData("/controller", "application/x-www-form-urlencoded", "name=lamp", "mvc form")]
    public async Task should_still_choose_between_endpoints_that_only_their_content_type_tells_apart(
        string url,
        string contentType,
        string body,
        string expected
    )
    {
        await using var app = await _StartAsync();

        using var response = await _PostAsync(app, url, contentType, body);
        using var neither = await _PostAsync(app, url, "text/plain", "x");

        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Contain(expected);
        neither.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Theory]
    [InlineData("/hosts/names", "admin.example", "shop.example")]
    [InlineData("/hosts/ports", "any.example:5001", "any.example:5002")]
    [InlineData("/hosts/suffix", "eu.admin.example", "shop.example")]
    public async Task should_refuse_an_anonymous_caller_first_when_another_host_serves_the_same_url(
        string url,
        string jsonHost,
        string formHost
    )
    {
        await using var app = await _StartAsync();

        using var anonymous = await _PostAsync(app, url, "text/plain", "x", host: jsonHost);
        using var known = await _PostAsync(app, url, "text/plain", "x", user: "alice", host: jsonHost);
        using var other = await _PostAsync(
            app,
            url,
            "application/x-www-form-urlencoded",
            "name=lamp",
            user: "alice",
            host: formHost
        );

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        known.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await other.Content.ReadAsStringAsync(AbortToken)).Should().Be("\"form lamp\"");
    }

    [Theory]
    [InlineData("/hosts/shared", "shop.example:5001")]
    [InlineData("/hosts/open", "shop.example")]
    [InlineData("/hosts/nested", "eu.example")]
    [InlineData("/hosts/case", "shop.example")]
    public async Task should_still_choose_by_content_type_between_endpoints_whose_hosts_overlap(string url, string host)
    {
        await using var app = await _StartAsync();

        using var json = await _PostAsync(
            app,
            url,
            "application/json",
            """{"name":"lamp"}""",
            user: "alice",
            host: host
        );
        using var form = await _PostAsync(
            app,
            url,
            "application/x-www-form-urlencoded",
            "name=lamp",
            user: "alice",
            host: host
        );

        (await json.Content.ReadAsStringAsync(AbortToken)).Should().Be("\"json lamp\"");
        (await form.Content.ReadAsStringAsync(AbortToken)).Should().Be("\"form lamp\"");
    }

    [Fact]
    public async Task should_answer_for_the_most_specific_route_instead_of_falling_through_to_another()
    {
        await using var app = await _StartAsync();

        using var anonymous = await _PostAsync(app, "/items/archive", "text/plain", "x");
        using var known = await _PostAsync(app, "/items/archive", "text/plain", "x", user: "alice");
        using var parameter = await _PostAsync(app, "/items/7", "text/plain", "x");

        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        known.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
        (await parameter.Content.ReadAsStringAsync(AbortToken)).Should().Be("\"item 7\"");
    }

    [Fact]
    public async Task should_keep_methods_of_one_url_apart()
    {
        await using var app = await _StartAsync();

        using var put = new HttpRequestMessage(HttpMethod.Put, "/methods") { Content = new StringContent("name=lamp") };
        put.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
        put.Headers.Add(HeaderUserHandler.Header, "alice");
        using var form = await app.GetTestClient().SendAsync(put, AbortToken);
        using var anonymous = await _PostAsync(app, "/methods", "text/plain", "x");
        using var delete = await app.GetTestClient().DeleteAsync("/methods", AbortToken);

        (await form.Content.ReadAsStringAsync(AbortToken)).Should().Be("\"form lamp\"");
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        delete.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task should_still_bind_an_enum_by_the_naming_of_the_host()
    {
        await using var app = await _StartAsync();

        using var bound = await _PostAsync(app, "/enum?size=extra_large", "application/json", """{"name":"lamp"}""");
        using var refused = await _PostAsync(app, "/enum?size=2", "application/json", """{"name":"lamp"}""");
        using var wrongType = await _PostAsync(app, "/enum?size=extra_large", "text/plain", "x");

        (await bound.Content.ReadAsStringAsync(AbortToken)).Should().Be("\"ExtraLarge lamp\"");
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrongType.StatusCode.Should().Be(HttpStatusCode.UnsupportedMediaType);
    }

    [Fact]
    public async Task should_leave_the_content_types_on_the_endpoint_the_document_reads()
    {
        await using var app = await _StartAsync();

        var endpoint = app
            .Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Single(x => string.Equals(x.RoutePattern.RawText, "/open", StringComparison.Ordinal));

        endpoint
            .Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IAcceptsMetadata>()!
            .ContentTypes.Should()
            .Equal("application/json");
    }

    private static async Task<HttpResponseMessage> _PostAsync(
        WebApplication app,
        string url,
        string contentType,
        string body,
        string? user = null,
        string? origin = null,
        string? host = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body) };
        request.Content.Headers.ContentType = null;
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        if (user is not null)
        {
            request.Headers.Add(HeaderUserHandler.Header, user);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        request.Headers.Host = host;

        return await app.GetTestClient().SendAsync(request, AbortToken);
    }

    private static async Task<string?> _ReadTitleAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));

        return body.RootElement.GetProperty("title").GetString();
    }

    private static async Task<WebApplication> _StartAsync(bool headless = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        builder.Services.AddAntiforgery();
        builder
            .Services.AddAuthentication("Header")
            .AddScheme<AuthenticationSchemeOptions, HeaderUserHandler>("Header", configureOptions: null);
        builder.Services.AddAuthorization();
        builder.Services.AddCors(options =>
            options.AddDefaultPolicy(policy => policy.WithOrigins("https://shop.example"))
        );
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("once", _ =>
                RateLimitPartition.GetTokenBucketLimiter("all", _ => new TokenBucketRateLimiterOptions
                {
                    TokenLimit = 1,
                    TokensPerPeriod = 1,
                    ReplenishmentPeriod = TimeSpan.FromHours(1),
                    AutoReplenishment = false,
                })
            );
        });

        if (headless)
        {
            builder.Services.AddSingleton(Substitute.For<IBuildInformationAccessor>());
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddHeadlessProblemDetails();
            builder.Services.ConfigureHeadlessMinimalApi();
            builder.Services.AddHeadlessEnumNaming(JsonNamingPolicy.SnakeCaseLower, EnumStorageNaming.MemberName);
        }

        builder.Services.AddControllers().AddApplicationPart(typeof(ContentTypeController).Assembly);

        var app = builder.Build();
        app.UseStatusCodePages();
        app.UseRouting();
        app.UseCors();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.UseAntiforgery();
        _Map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    private static void _Map(WebApplication app)
    {
        var secure = app.MapGroup("/protected").RequireAuthorization();
        secure.MapPost("/json", (NamedBody body) => TypedResults.Ok(body.Name));
        secure.MapPost("/form", ([FromForm] string name) => TypedResults.Ok(name)).DisableAntiforgery();

        app.MapPost("/open", (NamedBody body) => TypedResults.Ok(body.Name));
        app.MapPost("/optional", (NamedBody? body) => TypedResults.Ok(body?.Name ?? "none"));
        app.MapPost("/merge-patch", _EchoAsync).Accepts<NamedBody>("application/merge-patch+json");
        app.MapPost("/any-json", _EchoAsync).Accepts<NamedBody>("application/*+json");
        app.MapPost("/limited", (NamedBody body) => TypedResults.Ok(body.Name))
            .RequireCors()
            .RequireRateLimiting("once");
        app.MapPost("/enum", (Size size, NamedBody body) => TypedResults.Ok($"{size} {body.Name}"));

        app.MapPost("/same/{id}", (string id, NamedBody body) => TypedResults.Ok($"json {id} {body.Name}"));
        app.MapPost("/same/{id}", (string id, [FromForm] string name) => TypedResults.Ok($"form {id} {name}"))
            .DisableAntiforgery();
        app.MapPost("/renamed/{id}", (string id, NamedBody body) => TypedResults.Ok($"json {id} {body.Name}"));
        app.MapPost("/renamed/{key}", (string key, [FromForm] string name) => TypedResults.Ok($"form {key} {name}"))
            .DisableAntiforgery();

        mapHosts("/hosts/names", ["admin.example"], ["shop.example"]);
        mapHosts("/hosts/ports", ["*:5001"], ["*:5002"]);
        mapHosts("/hosts/suffix", ["*.admin.example"], ["shop.example", "*.store.example"]);
        mapHosts("/hosts/shared", ["admin.example", "shop.example:5001"], ["shop.example:5001"]);
        mapHosts("/hosts/open", ["shop.example"], []);
        mapHosts("/hosts/nested", ["*.example"], ["*.shop.example"]);
        mapHosts("/hosts/case", ["Shop.Example"], ["shop.example"]);

        app.MapPost("/items/archive", (NamedBody body) => TypedResults.Ok(body.Name)).RequireAuthorization();
        app.MapPost("/items/{id}", (string id) => TypedResults.Ok($"item {id}"));

        app.MapPost("/methods", (NamedBody body) => TypedResults.Ok($"json {body.Name}")).RequireAuthorization();
        app.MapPut("/methods", ([FromForm] string name) => TypedResults.Ok($"form {name}"))
            .RequireAuthorization()
            .DisableAntiforgery();

        app.MapControllers();

        void mapHosts(string url, string[] jsonHosts, string[] formHosts)
        {
            app.MapPost(url, (NamedBody body) => TypedResults.Ok($"json {body.Name}"))
                .RequireHost(jsonHosts)
                .RequireAuthorization();
            app.MapPost(url, ([FromForm] string name) => TypedResults.Ok($"form {name}"))
                .RequireHost(formHosts)
                .RequireAuthorization()
                .DisableAntiforgery();
        }
    }

    private static async Task<string> _EchoAsync(HttpRequest request)
    {
        using var reader = new StreamReader(request.Body);

        return await reader.ReadToEndAsync(AbortToken);
    }

    private sealed record NamedBody(string Name);

    private enum Size
    {
        Small = 0,
        ExtraLarge = 1,
    }

    private sealed class HeaderUserHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Header = "X-User";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(Header, out var user))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, user.ToString())], Scheme.Name);

            return Task.FromResult(
                AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name))
            );
        }
    }
}

[ApiController]
[Route("controller")]
public sealed class ContentTypeController : ControllerBase
{
    [HttpPost]
    [Consumes("application/json")]
    public string Json()
    {
        return "mvc json";
    }

    [HttpPost]
    [Consumes("application/x-www-form-urlencoded")]
    public string Form()
    {
        return "mvc form";
    }
}
