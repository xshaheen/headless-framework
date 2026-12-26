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
    public void should_never_map_a_group_again_without_the_policy_it_was_mapped_under()
    {
        // given
        using var services = _Services(services => services.AddModule<ShopModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapGroup("/admin").RequireAuthorization("Admins").MapEndpoints<OrderEndpoints>();
        app.MapEndpoints();

        // then
        _Routes(app).Should().Equal("/admin/orders", "/customers");
        _Policy(app, "/admin/orders").Should().Be("Admins");
        _Policy(app, "/customers").Should().BeNull();
    }

    [Fact]
    public void should_never_map_a_group_again_when_its_policy_is_on_an_outer_route_group()
    {
        using var services = _Services(services => services.AddModule<ShopModule>());
        var app = new TestEndpointRouteBuilder(services);

        app.MapGroup("/api").RequireAuthorization("Admins").MapGroup("/v1").MapEndpoints<OrderEndpoints>();
        app.MapEndpoints();

        _Routes(app).Should().Equal("/api/v1/orders", "/customers");
        _Policy(app, "/api/v1/orders").Should().Be("Admins");
    }

    [Fact]
    public void should_never_map_a_group_again_when_its_base_was_mapped_under_a_policy()
    {
        // given groups that run the Map method of a base, one of them generic
        using var services = _Services(services => services.AddModule<InheritingModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapGroup("/admin").RequireAuthorization("Admins").MapEndpoints<HealthBase>();
        app.MapEndpoints();

        // then
        _Routes(app).Should().BeEquivalentTo("/admin/health", "/Int32", "/String");
        _Policy(app, "/admin/health").Should().Be("Admins");
    }

    [Fact]
    public void should_map_the_endpoints_of_a_shared_base_once_when_two_modules_derive_from_it()
    {
        // given
        using var services = _Services(services =>
            services.AddModule<InheritingModule>().AddModule<OtherInheritingModule>()
        );
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapEndpoints();

        // then
        _Routes(app).Should().BeEquivalentTo("/health", "/Int32", "/String");
        var mapAgain = () => app.MapGroup("/admin").MapEndpoints<OtherHealthEndpoints>();
        mapAgain.Should().Throw<InvalidOperationException>().WithMessage("*OtherHealthEndpoints*already mapped*");
    }

    [Fact]
    public void should_put_every_group_of_one_module_under_a_prefix_and_a_policy()
    {
        // given
        using var services = _Services(services => services.AddModule<ShopModule>().AddModule<BillingModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when one group already has a place of its own
        app.MapEndpoints<OrderEndpoints>();
        app.MapGroup("/shop").RequireAuthorization("Staff").MapEndpoints<ShopModule>();
        app.MapEndpoints();

        // then
        _Routes(app).Should().BeEquivalentTo("/orders", "/shop/customers", "/invoices");
        _Policy(app, "/shop/customers").Should().Be("Staff");
        _Policy(app, "/invoices").Should().BeNull();
    }

    [Fact]
    public void should_refuse_a_policy_for_a_group_that_is_already_mapped_without_it()
    {
        // given
        using var services = _Services(services => services.AddModule<ShopModule>());
        var app = new TestEndpointRouteBuilder(services);
        app.MapEndpoints();

        // when
        var mapGroup = () => app.MapGroup("/admin").RequireAuthorization("Admins").MapEndpoints<OrderEndpoints>();
        var mapModule = () => app.MapGroup("/admin").RequireAuthorization("Admins").MapEndpoints<ShopModule>();

        // then
        mapGroup
            .Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*OrderEndpoints*already mapped*move it before*MapEndpoints()*");
        mapModule.Should().Throw<InvalidOperationException>().WithMessage("*ShopModule*already mapped*");
        _Routes(app).Should().Equal("/customers", "/orders");
    }

    [Fact]
    public void should_map_a_group_that_another_group_nests_only_there()
    {
        // given a module whose first group maps the second one under its own policy
        using var services = _Services(services => services.AddModule<NestingModule>());
        var app = new TestEndpointRouteBuilder(services);

        // when
        app.MapEndpoints();

        // then
        _Routes(app).Should().Equal("/nested/invoices");
        _Policy(app, "/nested/invoices").Should().Be("Staff");
    }

    [Fact]
    public void should_refuse_to_nest_a_group_that_is_already_mapped()
    {
        using var services = _Services(services => services.AddModule<NestingModule>());
        var app = new TestEndpointRouteBuilder(services);
        app.MapEndpoints<InvoiceEndpoints>();

        var act = () => app.MapEndpoints();

        act.Should().Throw<InvalidOperationException>().WithMessage("*InvoiceEndpoints*already mapped*");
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
    public async Task should_stop_the_start_of_an_application_that_leaves_a_group_unmapped()
    {
        // given
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddModule<ShopModule>();
        await using var app = builder.Build();
        app.MapEndpoints<OrderEndpoints>();

        // when
        var act = () => app.StartAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*CustomerEndpoints*app.MapEndpoints()*")
            .And.Message.Should()
            .NotContain("OrderEndpoints");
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
    public void should_keep_the_groups_of_parallel_hosts_apart()
    {
        // given one host maps a group under a policy, and the other maps everything at the root
        Parallel.For(0, 32, index =>
        {
            using var services = _Services(services => services.AddModule<ShopModule>());
            var app = new TestEndpointRouteBuilder(services);

            if (index % 2 == 0)
            {
                app.MapGroup("/admin").MapEndpoints<OrderEndpoints>();
            }

            app.MapEndpoints();

            _Routes(app).Should().Equal(index % 2 == 0 ? ["/admin/orders", "/customers"] : ["/customers", "/orders"]);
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

    private sealed class ShopModule : IModule, IEndpointGroup
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record<ShopModule>(services, typeof(CustomerEndpoints), typeof(OrderEndpoints));

        static void IEndpointGroup.Map(IEndpointRouteBuilder endpoints)
        {
            GeneratedEndpointGroups.MapUnlessMapped<CustomerEndpoints>(endpoints);
            GeneratedEndpointGroups.MapUnlessMapped<OrderEndpoints>(endpoints);
        }
    }

    private sealed class BillingModule : IModule, IEndpointGroup
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record<BillingModule>(services, typeof(InvoiceEndpoints));

        static void IEndpointGroup.Map(IEndpointRouteBuilder endpoints) =>
            GeneratedEndpointGroups.MapUnlessMapped<InvoiceEndpoints>(endpoints);
    }

    private sealed class NestingModule : IModule, IEndpointGroup
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record<NestingModule>(services, typeof(AreaEndpoints), typeof(InvoiceEndpoints));

        static void IEndpointGroup.Map(IEndpointRouteBuilder endpoints)
        {
            GeneratedEndpointGroups.MapUnlessMapped<AreaEndpoints>(endpoints);
            GeneratedEndpointGroups.MapUnlessMapped<InvoiceEndpoints>(endpoints);
        }
    }

    private sealed class InheritingModule : IModule, IEndpointGroup
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record<InheritingModule>(
                services,
                typeof(HealthEndpoints),
                typeof(NumberEndpoints),
                typeof(TextEndpoints)
            );

        static void IEndpointGroup.Map(IEndpointRouteBuilder endpoints)
        {
            GeneratedEndpointGroups.MapUnlessMapped<HealthEndpoints>(endpoints);
            GeneratedEndpointGroups.MapUnlessMapped<NumberEndpoints>(endpoints);
            GeneratedEndpointGroups.MapUnlessMapped<TextEndpoints>(endpoints);
        }
    }

    private sealed class OtherInheritingModule : IModule, IEndpointGroup
    {
        static void IModule.Register(IServiceCollection services) =>
            GeneratedEndpointGroups.Record<OtherInheritingModule>(services, typeof(OtherHealthEndpoints));

        static void IEndpointGroup.Map(IEndpointRouteBuilder endpoints) =>
            GeneratedEndpointGroups.MapUnlessMapped<OtherHealthEndpoints>(endpoints);
    }

    private abstract class HealthBase : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) => endpoints.MapGet("/health", () => "healthy");
    }

    private sealed class HealthEndpoints : HealthBase;

    private sealed class OtherHealthEndpoints : HealthBase;

    // One value type and one reference type, because the runtime compiles their static methods differently.
    private abstract class TypedBase<T> : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) =>
            endpoints.MapGet($"/{typeof(T).Name}", () => typeof(T).Name);
    }

    private sealed class NumberEndpoints : TypedBase<int>;

    private sealed class TextEndpoints : TypedBase<string>;

    private sealed class AreaEndpoints : IEndpointGroup
    {
        public static void Map(IEndpointRouteBuilder endpoints) =>
            endpoints.MapGroup("/nested").RequireAuthorization("Staff").MapEndpoints<InvoiceEndpoints>();
    }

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
