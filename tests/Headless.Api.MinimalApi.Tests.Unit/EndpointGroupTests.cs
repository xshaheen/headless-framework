// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Hosting;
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
        using var services = MinimalApiTestHost.CreateServices(services => services.AddModule<OrdersModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        var returned = app.MapEndpoints();

        // then
        returned.Should().BeSameAs(app);
        _Routes(app).Should().Equal("GET /orders/", "POST /orders/");
    }

    [Fact]
    public void should_apply_the_prefix_and_conventions_of_the_route_group_it_is_mapped_on()
    {
        // given
        using var services = MinimalApiTestHost.CreateServices(services => services.AddModule<OrdersModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapGroup("/v1").RequireAuthorization().MapEndpoints();

        // then
        _Routes(app).Should().Equal("GET /v1/orders/", "POST /v1/orders/");
        _Endpoints(app).Should().OnlyContain(endpoint => endpoint.Metadata.GetMetadata<IAuthorizeData>() != null);
    }

    [Fact]
    public void should_let_several_groups_map_the_same_api_surface()
    {
        // given
        using var services = MinimalApiTestHost.CreateServices(services =>
            services
                .AddHeadlessApiSurface("portal", surface => surface.RoutePrefix = "portal")
                .AddModule<PortalModule>()
        );
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapEndpoints();

        // then
        _Routes(app).Should().Equal("GET /portal/profile", "GET /portal/invoices");
    }

    [Fact]
    public void should_map_a_group_that_implements_map_explicitly()
    {
        // given
        using var services = MinimalApiTestHost.CreateServices(services => services.AddModule<ExplicitModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapEndpoints();

        // then
        _Routes(app).Should().Equal("GET /explicit");
    }

    private static IEnumerable<RouteEndpoint> _Endpoints(IEndpointRouteBuilder app) =>
        app.DataSources.SelectMany(source => source.Endpoints).Cast<RouteEndpoint>();

    private static IEnumerable<string> _Routes(IEndpointRouteBuilder app) =>
        _Endpoints(app)
            .Select(endpoint =>
                $"{endpoint.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods.Single()} /{endpoint.RoutePattern.RawText!.TrimStart('/')}"
            );

    private sealed class OrdersModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record(
                services,
                GeneratedEndpointGroups.Map<OrderEndpoints>,
                typeof(OrderEndpoints)
            );
    }

    private sealed class PortalModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record(
                services,
                static endpoints =>
                {
                    GeneratedEndpointGroups.Map<PortalProfileEndpoints>(endpoints);
                    GeneratedEndpointGroups.Map<PortalInvoiceEndpoints>(endpoints);
                },
                typeof(PortalProfileEndpoints),
                typeof(PortalInvoiceEndpoints)
            );
    }

    private sealed class ExplicitModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record(
                services,
                GeneratedEndpointGroups.Map<ExplicitEndpoints>,
                typeof(ExplicitEndpoints)
            );
    }

    private sealed class ExplicitEndpoints : IEndpointGroup
    {
        static void IEndpointGroup.Map(IEndpointRouteBuilder endpoints) =>
            endpoints.MapGet("/explicit", () => "explicit");
    }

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
