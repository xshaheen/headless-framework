// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Covers <c>MapEndpoints()</c> over the modules of a host. The modules are written as the generator writes them, so that
/// one project can hold two of them.
/// </summary>
public sealed class ModuleEndpointsTests : TestBase
{
    [Fact]
    public void should_map_every_group_of_every_added_module()
    {
        // given
        using var services = _Services(services => services.AddModule<ShopModule>().AddModule<BillingModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        var returned = app.MapEndpoints();

        // then
        returned.Should().BeSameAs(app);
        _Routes(app).Should().Equal("/customers", "/orders", "/invoices");
    }

    [Fact]
    public void should_map_a_group_once_when_its_module_is_added_twice()
    {
        using var services = _Services(services => services.AddModule<ShopModule>().AddModule<ShopModule>());
        var app = new TestEndpointRouteBuilder(services);

        app.MapEndpoints();

        _Routes(app).Should().Equal("/customers", "/orders");
    }

    [Fact]
    public void should_map_the_groups_that_inherit_their_map_method()
    {
        // given groups that run the Map method of a base, one of them generic
        using var services = _Services(services => services.AddModule<InheritingModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapEndpoints();

        // then
        _Routes(app).Should().BeEquivalentTo("/health", "/Int32", "/String");
    }

    [Fact]
    public void should_put_every_group_under_the_prefix_and_policy_of_the_route_group()
    {
        // given
        using var services = _Services(services => services.AddModule<ShopModule>().AddModule<BillingModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapGroup("/api").RequireAuthorization("Staff").MapEndpoints();

        // then
        _Routes(app).Should().Equal("/api/customers", "/api/orders", "/api/invoices");
        _Policy(app, "/api/orders").Should().Be("Staff");
        _Policy(app, "/api/invoices").Should().Be("Staff");
    }

    [Fact]
    public void should_refuse_a_second_call_that_would_map_nothing()
    {
        using var services = _Services(services => services.AddModule<ShopModule>());
        var app = new TestEndpointRouteBuilder(services);
        app.MapEndpoints();

        var act = () => app.MapGroup("/v2").MapEndpoints();

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*already mapped every endpoint group*Call it once*");
    }

    [Fact]
    public void should_name_the_missing_registration_when_no_module_has_a_group()
    {
        using var services = _Services(_ => { });
        var app = new TestEndpointRouteBuilder(services);

        var act = () => app.MapEndpoints();

        act.Should().Throw<InvalidOperationException>().WithMessage("*services.AddModule<AppModule>()*");
    }

    [Fact]
    public void should_reject_a_null_route_builder()
    {
        var act = () => ((IEndpointRouteBuilder)null!).MapEndpoints();

        act.Should().Throw<ArgumentNullException>().WithParameterName("endpoints");
    }

    [Fact]
    public async Task should_answer_on_every_route_when_the_application_maps_its_modules()
    {
        // given
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddModule<ShopModule>();
        await using var app = builder.Build();
        app.MapEndpoints();

        // when
        await app.StartAsync(AbortToken);

        // then
        using var client = app.GetTestClient();
        (await client.GetStringAsync("/orders", AbortToken)).Should().Be("orders");
        (await client.GetStringAsync("/customers", AbortToken)).Should().Be("customers");
    }

    [Fact]
    public async Task should_stop_the_start_of_an_application_that_never_maps_its_groups()
    {
        // given
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddModule<ShopModule>();
        await using var app = builder.Build();

        // when
        var act = () => app.StartAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*CustomerEndpoints*OrderEndpoints*app.MapEndpoints()*"
        );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_check_a_host_that_maps_its_endpoints_while_the_server_starts(bool mapsEndpoints)
    {
        // given
        using var host = new HostBuilder()
            .ConfigureWebHost(web =>
                web.UseTestServer()
                    .ConfigureServices(services => services.AddRouting().AddModule<ShopModule>())
                    .Configure(app =>
                    {
                        app.UseRouting();
                        app.UseEndpoints(endpoints =>
                        {
                            if (mapsEndpoints)
                            {
                                endpoints.MapEndpoints();
                            }
                        });
                    })
            )
            .Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        if (mapsEndpoints)
        {
            await act.Should().NotThrowAsync();
            (await host.GetTestClient().GetStringAsync("/orders", AbortToken)).Should().Be("orders");
        }
        else
        {
            await act.Should()
                .ThrowAsync<InvalidOperationException>()
                .WithMessage("*OrderEndpoints*app.MapEndpoints()*");
        }
    }

    [Fact]
    public async Task should_start_a_worker_that_adds_a_module_with_endpoint_groups()
    {
        // given a host with no web server, which has nothing to map the groups on
        using var host = new HostBuilder().ConfigureServices(services => services.AddModule<ShopModule>()).Build();

        // when
        var act = async () =>
        {
            await host.StartAsync(AbortToken);
            await host.StopAsync(AbortToken);
        };

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void should_keep_the_mappings_of_parallel_hosts_apart()
    {
        // given one host maps its groups under a prefix, and the other maps them at the root
        Parallel.For(0, 32, index =>
        {
            using var services = _Services(services => services.AddModule<ShopModule>());
            var app = new TestEndpointRouteBuilder(services);

            if (index % 2 == 0)
            {
                app.MapGroup("/admin").MapEndpoints();
            }
            else
            {
                app.MapEndpoints();
            }

            _Routes(app)
                .Should()
                .Equal(index % 2 == 0 ? ["/admin/customers", "/admin/orders"] : ["/customers", "/orders"]);
        });
    }

    private static ServiceProvider _Services(Action<IServiceCollection> configure) =>
        MinimalApiTestHost.CreateServices(configure);

    private static IEnumerable<string> _Routes(TestEndpointRouteBuilder app) =>
        app.DataSources.SelectMany(source => source.Endpoints).Cast<RouteEndpoint>().Select(_Route);

    private static string? _Policy(TestEndpointRouteBuilder app, string route) =>
        app
            .DataSources.SelectMany(source => source.Endpoints)
            .Cast<RouteEndpoint>()
            .Single(endpoint => string.Equals(_Route(endpoint), route, StringComparison.Ordinal))
            .Metadata.GetMetadata<IAuthorizeData>()
            ?.Policy;

    private static string _Route(RouteEndpoint endpoint) => endpoint.RoutePattern.RawText!;

    private sealed class ShopModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record(
                services,
                static endpoints =>
                {
                    GeneratedEndpointGroups.Map<CustomerEndpoints>(endpoints);
                    GeneratedEndpointGroups.Map<OrderEndpoints>(endpoints);
                },
                typeof(CustomerEndpoints),
                typeof(OrderEndpoints)
            );
    }

    private sealed class BillingModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record(
                services,
                GeneratedEndpointGroups.Map<InvoiceEndpoints>,
                typeof(InvoiceEndpoints)
            );
    }

    private sealed class InheritingModule : IModule
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record(
                services,
                static endpoints =>
                {
                    GeneratedEndpointGroups.Map<HealthEndpoints>(endpoints);
                    GeneratedEndpointGroups.Map<NumberEndpoints>(endpoints);
                    GeneratedEndpointGroups.Map<TextEndpoints>(endpoints);
                },
                typeof(HealthEndpoints),
                typeof(NumberEndpoints),
                typeof(TextEndpoints)
            );
    }

    private abstract class HealthBase : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/health", () => "healthy");
    }

    private sealed class HealthEndpoints : HealthBase;

    // One value type and one reference type, because the runtime compiles their static methods differently.
    private abstract class TypedBase<T> : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) =>
            endpoints.MapGet($"/{typeof(T).Name}", () => typeof(T).Name);
    }

    private sealed class NumberEndpoints : TypedBase<int>;

    private sealed class TextEndpoints : TypedBase<string>;

    private sealed class CustomerEndpoints : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/customers", () => "customers");
    }

    private sealed class OrderEndpoints : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/orders", () => "orders");
    }

    private sealed class InvoiceEndpoints : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/invoices", () => "invoices");
    }
}
