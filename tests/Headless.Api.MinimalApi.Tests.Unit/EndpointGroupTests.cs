// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class EndpointGroupTests : TestBase
{
    [Fact]
    public void should_map_the_endpoints_of_a_group_on_the_application()
    {
        // given
        using var services = MinimalApiTestHost.CreateServices();
        var app = new TestEndpointRouteBuilder(services);

        // when
        var returned = app.MapEndpoints<OrderEndpoints>();

        // then
        returned.Should().BeSameAs(app);
        _Routes(app).Should().Equal("GET /orders/", "POST /orders/");
    }

    [Fact]
    public void should_apply_the_prefix_and_conventions_of_the_route_group_it_is_mapped_on()
    {
        // given
        using var services = MinimalApiTestHost.CreateServices();
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapGroup("/v1").RequireAuthorization().MapEndpoints<OrderEndpoints>();

        // then
        _Routes(app).Should().Equal("GET /v1/orders/", "POST /v1/orders/");
        _Endpoints(app).Should().OnlyContain(endpoint => endpoint.Metadata.GetMetadata<IAuthorizeData>() != null);
    }

    [Fact]
    public void should_let_several_groups_map_the_same_api_surface()
    {
        // given
        using var services = MinimalApiTestHost.CreateServices(services =>
            services.AddHeadlessApiSurface("portal", surface => surface.RoutePrefix = "portal")
        );
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapEndpoints<PortalProfileEndpoints>().MapEndpoints<PortalInvoiceEndpoints>();

        // then
        _Routes(app).Should().Equal("GET /portal/profile", "GET /portal/invoices");
    }

    [Fact]
    public void should_reject_a_null_route_builder()
    {
        var act = () => ((IEndpointRouteBuilder)null!).MapEndpoints<OrderEndpoints>();

        act.Should().Throw<ArgumentNullException>().WithParameterName("endpoints");
    }

    private static IEnumerable<RouteEndpoint> _Endpoints(IEndpointRouteBuilder app) =>
        app.DataSources.SelectMany(source => source.Endpoints).Cast<RouteEndpoint>();

    private static IEnumerable<string> _Routes(IEndpointRouteBuilder app) =>
        _Endpoints(app)
            .Select(endpoint =>
                $"{endpoint.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods.Single()} /{endpoint.RoutePattern.RawText!.TrimStart('/')}"
            );

    private sealed class OrderEndpoints : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints)
        {
            var orders = endpoints.MapGroup("/orders");
            orders.MapGet("/", () => "orders");
            orders.MapPost("/", () => "created");
        }
    }

    private sealed class PortalProfileEndpoints : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) =>
            endpoints.MapApiSurface("portal").MapGet("/profile", () => "profile");
    }

    private sealed class PortalInvoiceEndpoints : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) =>
            endpoints.MapApiSurface("portal").MapGet("/invoices", () => "invoices");
    }
}
