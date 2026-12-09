// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.Resources;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Tests.Filters;

/// <summary>
/// Pins that the request attributes a Minimal API handler carries act on it, as MVC makes them act on an action, under
/// EnforceEndpointAttributes(), RequireIfMatch(), and MapApiSurface.
/// </summary>
public sealed class EndpointAttributeConventionsTests : TestBase
{
    [Fact]
    public async Task should_answer_428_when_a_handler_marked_require_if_match_gets_no_if_match()
    {
        var context = await _InvokeAsync(
            endpoints =>
                endpoints.MapGroup("").EnforceEndpointAttributes().MapPut("/orders", [RequireIfMatch] () => "ran"),
            "/orders"
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
        (await _ReadTextAsync(context)).Should().Contain(GeneralErrorCodes.IfMatchRequired);
    }

    [Fact]
    public async Task should_pass_the_if_match_tag_to_a_handler_marked_require_if_match()
    {
        var context = await _InvokeAsync(
            endpoints =>
                endpoints
                    .MapGroup("")
                    .EnforceEndpointAttributes()
                    .MapPut("/orders", [RequireIfMatch] (IIfMatchContext ifMatch) => ifMatch.EntityTag!.OpaqueValue),
            "/orders",
            request => request.Headers.IfMatch = "\"revision-42\""
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await _ReadTextAsync(context)).Should().Be("revision-42");
    }

    [Theory]
    [InlineData("*")]
    [InlineData("W/\"revision-42\"")]
    [InlineData("\"one\", \"two\"")]
    public async Task should_answer_400_when_if_match_is_not_one_strong_tag(string value)
    {
        var context = await _InvokeAsync(
            endpoints => endpoints.MapPut("/orders", () => "ran").RequireIfMatch(),
            "/orders",
            request => request.Headers.IfMatch = value
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await _ReadTextAsync(context)).Should().Contain(GeneralErrorCodes.IfMatchInvalid);
    }

    [Fact]
    public async Task should_answer_400_when_if_match_uses_multiple_header_fields()
    {
        var context = await _InvokeAsync(
            endpoints => endpoints.MapPut("/orders", () => "ran").RequireIfMatch(),
            "/orders",
            request => request.Headers.IfMatch = new StringValues(["\"one\"", "\"two\""])
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Theory]
    [InlineData(true, StatusCodes.Status200OK)]
    [InlineData(false, StatusCodes.Status400BadRequest)]
    public async Task should_apply_the_configured_if_match_validator(bool uint32Tag, int expectedStatus)
    {
        var value = uint32Tag ? EntityTag.FromUInt32(42).HeaderValue : "\"revision-42\"";

        var context = await _InvokeAsync(
            endpoints => endpoints.MapPut("/orders", () => "ran").RequireIfMatch(),
            "/orders",
            request => request.Headers.IfMatch = value,
            configure: services =>
                services.AddHeadlessMinimalApiEntityTagConcurrency(options =>
                    options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)
                )
        );

        context.Response.StatusCode.Should().Be(expectedStatus);
    }

    [Fact]
    public async Task should_require_if_match_on_every_endpoint_of_a_group_marked_require_if_match()
    {
        static void map(IEndpointRouteBuilder endpoints)
        {
            var orders = endpoints.MapGroup("/orders").RequireIfMatch();
            orders.MapPut("/", () => "ran");
            orders.MapPatch("/lines", () => "ran");
        }

        var put = await _InvokeAsync(map, "/orders/");
        var patch = await _InvokeAsync(map, "/orders/lines");

        put.Response.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
        patch.Response.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
    }

    [Fact]
    public async Task should_enforce_require_if_match_added_as_endpoint_metadata_under_a_group_convention()
    {
        var context = await _InvokeAsync(
            endpoints =>
                endpoints
                    .MapGroup("")
                    .EnforceEndpointAttributes()
                    .MapPut("/orders", () => "ran")
                    .WithMetadata(new RequireIfMatchAttribute()),
            "/orders"
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
    }

    [Fact]
    public async Task should_check_if_match_once_when_the_attribute_the_method_and_the_convention_all_apply()
    {
        var checks = 0;

        var context = await _InvokeAsync(
            endpoints =>
                endpoints
                    .MapGroup("")
                    .EnforceEndpointAttributes()
                    .RequireIfMatch()
                    .MapPut("/orders", [RequireIfMatch] () => "ran")
                    .RequireIfMatch()
                    .EnforceEndpointAttributes(),
            "/orders",
            request => request.Headers.IfMatch = "\"revision-42\"",
            configure: services =>
                services.AddHeadlessMinimalApiEntityTagConcurrency(options =>
                    options.IfMatchValidator = _ =>
                    {
                        checks++;
                        return true;
                    }
                )
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        checks.Should().Be(1);
    }

    [Theory]
    [InlineData("/development-only", "Production", StatusCodes.Status404NotFound)]
    [InlineData("/development-only", "Development", StatusCodes.Status200OK)]
    [InlineData("/not-in-production", "Production", StatusCodes.Status404NotFound)]
    [InlineData("/not-in-production", "Development", StatusCodes.Status200OK)]
    public async Task should_answer_404_outside_the_environment_a_handler_attribute_names(
        string route,
        string environment,
        int expectedStatus
    )
    {
        var context = await _InvokeAsync(
            endpoints =>
            {
                var group = endpoints.MapGroup("").EnforceEndpointAttributes();
                group.MapGet("/development-only", [RequireEnvironment("Development")] () => "ran");
                group.MapGet("/not-in-production", [BlockInEnvironment("Production")] () => "ran");
            },
            route,
            environment: environment
        );

        context.Response.StatusCode.Should().Be(expectedStatus);
    }

    [Fact]
    public async Task should_check_the_environment_once_when_the_convention_applies_from_several_places()
    {
        var restriction = new CountingRestriction();

        var context = await _InvokeAsync(
            endpoints =>
                endpoints
                    .MapGroup("")
                    .EnforceEndpointAttributes()
                    .EnforceEndpointAttributes()
                    .MapGet("/restricted", () => "ran")
                    .WithMetadata(restriction)
                    .EnforceEndpointAttributes(),
            "/restricted"
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        restriction.Calls.Should().Be(1);
    }

    [Fact]
    public async Task should_answer_404_before_checking_if_match_when_the_endpoint_is_missing_from_the_environment()
    {
        var context = await _InvokeAsync(
            endpoints =>
                endpoints
                    .MapGroup("")
                    .EnforceEndpointAttributes()
                    .MapPut("/orders", [RequireEnvironment("Development")] [RequireIfMatch] () => "ran"),
            "/orders"
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task should_vary_by_accept_language_once_when_the_handler_attribute_and_the_convention_both_apply()
    {
        var context = await _InvokeAsync(
            endpoints =>
                endpoints
                    .MapGroup("")
                    .EnforceEndpointAttributes()
                    .VaryByAcceptLanguage()
                    .MapGet("/localized", [VaryByAcceptLanguage] () => "ran"),
            "/localized"
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Headers.Vary.ToString().Should().Be(HeaderNames.AcceptLanguage);
    }

    [Fact]
    public async Task should_vary_by_accept_language_when_only_the_handler_attribute_applies()
    {
        var context = await _InvokeAsync(
            endpoints =>
                endpoints
                    .MapGroup("")
                    .EnforceEndpointAttributes()
                    .MapGet("/localized", [VaryByAcceptLanguage] () => "ran"),
            "/localized"
        );

        context.Response.Headers.Vary.ToString().Should().Be(HeaderNames.AcceptLanguage);
    }

    [Fact]
    public async Task should_leave_an_unmarked_endpoint_unchanged()
    {
        var context = await _InvokeAsync(
            endpoints => endpoints.MapGroup("").EnforceEndpointAttributes().MapPut("/plain", () => "ran"),
            "/plain"
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Headers.Vary.Should().BeEmpty();
        (await _ReadTextAsync(context)).Should().Be("ran");
    }

    [Fact]
    public async Task should_not_enforce_a_handler_attribute_without_the_convention()
    {
        // The attribute alone documents the endpoint in OpenAPI; only the convention enforces it.
        var context = await _InvokeAsync(
            endpoints => endpoints.MapGroup("").MapPut("/orders", [RequireIfMatch] () => "ran"),
            "/orders"
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task should_answer_404_before_checking_enum_values_on_a_surface_endpoint_missing_from_the_environment()
    {
        var context = await _InvokeAsync(
            endpoints =>
                endpoints
                    .MapApiSurface("portal")
                    .MapGet("/orders", [RequireEnvironment("Development")] (OrderStatus status) => status.ToString()),
            "/orders",
            request => request.QueryString = new QueryString("?status=1"),
            configure: services => services.AddHeadlessApiSurface("portal")
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [InlineData("surface-and-endpoint")]
    [InlineData("group-then-enum-guard")]
    [InlineData("nested-group")]
    [InlineData("endpoint-twice")]
    [InlineData("group-then-require-if-match")]
    public async Task should_answer_404_before_any_other_check_wherever_the_convention_is_added(string placement)
    {
        var context = await _InvokeAsync(
            endpoints =>
            {
                var handler = [RequireEnvironment("Development")] (OrderStatus status) => status.ToString();

                _ = placement switch
                {
                    "surface-and-endpoint" => endpoints
                        .MapApiSurface("portal")
                        .MapGet("/orders", handler)
                        .EnforceEndpointAttributes(),
                    "group-then-enum-guard" => endpoints
                        .MapGroup("")
                        .EnforceEndpointAttributes()
                        .RejectEnumNumbers()
                        .MapGet("/orders", handler),
                    "nested-group" => endpoints
                        .MapGroup("")
                        .RejectEnumNumbers()
                        .MapGroup("")
                        .EnforceEndpointAttributes()
                        .MapGet("/orders", handler),
                    "endpoint-twice" => endpoints
                        .MapGroup("")
                        .RejectEnumNumbers()
                        .MapGet("/orders", handler)
                        .EnforceEndpointAttributes()
                        .EnforceEndpointAttributes(),
                    _ => endpoints.MapGroup("").EnforceEndpointAttributes().RequireIfMatch().MapGet("/orders", handler),
                };
            },
            "/orders",
            request => request.QueryString = new QueryString("?status=1"),
            configure: services => services.AddHeadlessApiSurface("portal")
        );

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    private static async Task<DefaultHttpContext> _InvokeAsync(
        Action<IEndpointRouteBuilder> map,
        string route,
        Action<HttpRequest>? arrange = null,
        string environment = "Production",
        Action<IServiceCollection>? configure = null
    )
    {
        // The response is read after the call, which needs no service, so the container ends with it.
        await using var services = MinimalApiTestHost.CreateServices(services =>
        {
            var hostEnvironment = Substitute.For<IHostEnvironment>();
            hostEnvironment.EnvironmentName.Returns(environment);
            services.AddSingleton(hostEnvironment);
            services.AddHeadlessMinimalApiEntityTagConcurrency();
            configure?.Invoke(services);
        });
        var endpoints = new TestEndpointRouteBuilder(services);
        map(endpoints);
        var endpoint = endpoints
            .DataSources.SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(x => string.Equals("/" + x.RoutePattern.RawText?.TrimStart('/'), route, StringComparison.Ordinal));
        var context = MinimalApiTestHost.CreateHttpContext(services);
        arrange?.Invoke(context.Request);

        await endpoint.RequestDelegate!(context);

        return context;
    }

    private static async Task<string> _ReadTextAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);

        return await reader.ReadToEndAsync(AbortToken);
    }

    private enum OrderStatus
    {
        Open = 1,
        Closed = 2,
    }

    private sealed class CountingRestriction : IEnvironmentRestrictionMetadata
    {
        public int Calls { get; private set; }

        public bool IsAvailableIn(IHostEnvironment environment)
        {
            Calls++;
            return true;
        }
    }
}
