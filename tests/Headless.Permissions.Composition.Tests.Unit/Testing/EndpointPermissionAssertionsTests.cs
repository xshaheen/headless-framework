// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Api;
using Headless.Dashboard;
using Headless.Permissions;
using Headless.Permissions.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests.Testing;

public sealed class EndpointPermissionAssertionsTests : TestBase
{
    private const string _Permission = "Orders.Edit";
    private const string _RegisteredPolicy = "Admins";

    [Fact]
    public async Task should_pass_when_every_minimal_api_endpoint_declares_its_authorization()
    {
        // given
        await using var app = await _StartAsync(app =>
        {
            app.MapPut("/orders/{id}", (int id) => id).RequireAuthorization(_Permission);
            app.MapGet("/health", () => "ok").AllowAnonymous();
            app.MapGet("/me", () => "me")
                .RequireAuthorization()
                .WithMetadata(new ExemptFromPermissionsAttribute("own profile"));
            app.MapGet("/admin", () => "admin").RequireAuthorization(_RegisteredPolicy);
            app.MapGet("/inline", () => "inline").RequireAuthorization(policy => policy.RequireRole("ops"));
            app.MapGet("/requirement", () => "requirement").WithMetadata(new OperatorRequirementData());
            app.MapGet("/opened", () => "opened").RequireAuthorization(_Permission).AllowAnonymous();
            app.MapGroup("/team").RequireAuthorization(_Permission).MapGet("/public", () => "public").AllowAnonymous();
        });

        // when
        var act = () => EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_pass_when_every_controller_action_declares_its_authorization()
    {
        // given
        await using var app = await _StartAsync(controllers: [typeof(DeclaredOrdersController)]);

        // when
        var act = () => EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_list_each_endpoint_without_a_permission_name_in_strict_mode()
    {
        // given
        await using var app = await _StartAsync(
            app =>
            {
                var admin = app.MapGroup("/ops").RequireAuthorization(_RegisteredPolicy);
                admin.MapGet("/audit", () => "audit");
                admin.MapPut("/orders", () => "orders").RequireAuthorization(_Permission);
                admin.MapGet("/public", () => "public").AllowAnonymous();
                admin.MapGet("/me", () => "me").WithMetadata(new ExemptFromPermissionsAttribute("own profile"));
                app.MapGet("/inline", () => "inline").RequireAuthorization(policy => policy.RequireRole("ops"));
                app.MapGet("/requirement", () => "requirement").WithMetadata(new OperatorRequirementData());
            },
            controllers: [typeof(DeclaredOrdersController)],
            mapControllers: routes => routes.MapControllers().RequireAuthorization(_RegisteredPolicy)
        );

        await EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);
        await EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services, _ => { });

        // when
        var act = () =>
            EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services, options =>
                options.RequirePermissionName = true
            );

        // then
        var failure = (await act.Should().ThrowAsync<Exception>()).Which.Message;
        failure
            .Should()
            .Contain("4 endpoint(s) declare none")
            .And.Contain("GET /ops/audit: policy 'Admins' is not a permission name")
            .And.MatchRegex(@"GET /mvc/orders/admin \([^\r\n]+\): policy 'Admins' is not a permission name")
            .And.Contain("GET /inline: attached authorization declares no permission name")
            .And.Contain("GET /requirement: attached authorization declares no permission name");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_accept_a_typed_permission_in_both_modes_and_list_an_undefined_one(bool requireName)
    {
        // given
        await using var app = await _StartAsync(app =>
        {
            app.MapPut("/orders", () => "orders").RequirePermission(Permission.FromRuntimeName(_Permission));
            app.MapGroup("/team")
                .RequirePermission(Permission.FromRuntimeName(_Permission))
                .MapGet("/orders", () => "orders");
            app.MapGet("/reports", () => "reports").RequirePermission(Permission.FromRuntimeName("Orders.Typo"));
        });

        // when
        var act = () =>
            EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services, options =>
                options.RequirePermissionName = requireName
            );

        // then
        (await act.Should().ThrowAsync<Exception>())
            .Which.Message.Should()
            .Contain("1 endpoint(s) declare none")
            .And.Contain("GET /reports: ")
            .And.Contain("Orders.Typo");
    }

    [Fact]
    public async Task should_skip_excluded_endpoints_before_checking_their_authorization()
    {
        // given
        await using var app = await _StartAsync(app =>
        {
            app.MapPut("/orders", () => "orders").RequireAuthorization(_Permission);
            app.MapGet("/dashboard", () => "dashboard")
                .RequireAuthorization(policy => policy.RequireAuthenticatedUser())
                .RequireAuthorization("Dashboard.MappedElsewhere");
        });

        // when
        var act = () =>
            EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services, options =>
            {
                options.RequirePermissionName = true;
                options.Exclude = endpoint => endpoint.Metadata.GetMetadata<AuthorizationPolicy>() is not null;
            });

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_match_permission_names_with_the_configured_policy_prefix()
    {
        // given
        await using var app = await _StartAsync(
            app =>
            {
                app.MapPut("/orders", () => "orders").RequireAuthorization("permission:" + _Permission);
                app.MapGet("/admin", () => "admin").RequireAuthorization(_Permission);
            },
            configure: services =>
            {
                services.Configure<PermissionManagementOptions>(options => options.PolicyNamePrefix = "permission:");
                services.AddAuthorizationBuilder().AddPolicy(_Permission, policy => policy.RequireRole("admin"));
            }
        );

        // when
        var act = () =>
            EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services, options =>
                options.RequirePermissionName = true
            );

        // then
        (await act.Should().ThrowAsync<Exception>())
            .Which.Message.Should()
            .Contain("1 endpoint(s) declare none")
            .And.Contain("GET /admin: policy 'Orders.Edit' is not a permission name");
    }

    [Theory]
    [InlineData("none", "no authorization metadata")]
    [InlineData("bare", "[Authorize] names no policy")]
    [InlineData("roles", "[Authorize] names roles but no policy")]
    [InlineData("exempt-only", "[ExemptFromPermissions] waives the permission, not sign-in")]
    [InlineData("unknown", "policy 'Orders.Typo' is neither a defined permission nor a registered policy")]
    [InlineData("anonymous-unknown", "policy 'Orders.Typo' is neither a defined permission nor a registered policy")]
    [InlineData("attached-unknown", "policy 'Orders.Typo' is neither a defined permission nor a registered policy")]
    [InlineData(
        "anonymous-group",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids policy 'Orders.Edit'"
    )]
    [InlineData(
        "anonymous-then-permission",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids policy 'Orders.Edit'"
    )]
    [InlineData(
        "anonymous-then-required",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids permission 'Orders.Edit'; anonymous"
    )]
    [InlineData(
        "anonymous-then-attached",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids permission 'Orders.Edit'; anonymous"
    )]
    [InlineData(
        "anonymous-then-other",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids its RolesAuthorizationRequirement; anonymous"
    )]
    [InlineData(
        "anonymous-group-bare",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids [Authorize]; anonymous"
    )]
    [InlineData(
        "anonymous-group-exempt",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids [Authorize]; anonymous"
    )]
    [InlineData(
        "anonymous-then-bare",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids [Authorize]; anonymous"
    )]
    [InlineData(
        "anonymous-then-roles",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids [Authorize(Roles = \"ops\")]; anonymous"
    )]
    [InlineData(
        "anonymous-then-schemes",
        "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids [Authorize(AuthenticationSchemes = \"Bearer\")]; anonymous"
    )]
    public async Task should_fail_naming_route_and_method_when_minimal_api_endpoint_declares_no_decision(
        string shape,
        string reason
    )
    {
        // given
        await using var app = await _StartAsync(app =>
        {
            app.MapPut("/orders/{id}", (int id) => id).RequireAuthorization(_Permission);

            IEndpointRouteBuilder routes = shape.StartsWith("anonymous-group", StringComparison.Ordinal)
                ? app.MapGroup("").AllowAnonymous()
                : app;
            var reports = routes.MapGet("/reports", () => "reports");

            _ = shape switch
            {
                "none" => reports,
                "bare" => reports.RequireAuthorization(),
                "roles" => reports.WithMetadata(new AuthorizeAttribute { Roles = "ops" }),
                "exempt-only" => reports.WithMetadata(new ExemptFromPermissionsAttribute("public report")),
                "anonymous-unknown" => reports.AllowAnonymous().RequireAuthorization("Orders.Typo"),
                "anonymous-group" => reports.RequireAuthorization(_Permission),
                "anonymous-group-bare" => reports.RequireAuthorization(),
                "anonymous-group-exempt" => reports
                    .RequireAuthorization()
                    .WithMetadata(new ExemptFromPermissionsAttribute("own profile")),
                "anonymous-then-permission" => reports.AllowAnonymous().RequireAuthorization(_Permission),
                "anonymous-then-bare" => reports.AllowAnonymous().RequireAuthorization(),
                "anonymous-then-roles" => reports
                    .AllowAnonymous()
                    .WithMetadata(new AuthorizeAttribute { Roles = "ops" }),
                "anonymous-then-schemes" => reports
                    .AllowAnonymous()
                    .WithMetadata(new AuthorizeAttribute { AuthenticationSchemes = "Bearer" }),
                "anonymous-then-required" => reports
                    .AllowAnonymous()
                    .RequirePermission(Permission.FromRuntimeName(_Permission)),
                "anonymous-then-attached" => reports
                    .AllowAnonymous()
                    .RequireAuthorization(policy =>
                        policy.AddRequirements(new PermissionRequirement(Permission.FromRuntimeName(_Permission)))
                    ),
                "anonymous-then-other" => reports.AllowAnonymous().WithMetadata(new OperatorRequirementData()),
                "attached-unknown" => reports
                    .RequireAuthorization(policy => policy.RequireAuthenticatedUser())
                    .RequireAuthorization("Orders.Typo"),
                _ => reports.RequireAuthorization("Orders.Typo"),
            };
        });

        // when
        var act = () => EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);

        // then
        var failure = (await act.Should().ThrowAsync<Exception>()).Which.Message;
        failure.Should().Contain("1 endpoint(s) declare none").And.Contain($"GET /reports: {reason}");
        failure.Should().NotContain("/orders/");
    }

    [Theory]
    [InlineData("anonymous-controller", "GET /mvc/anonymous (")]
    [InlineData("anonymous-map-controllers", "GET /mvc/permission (")]
    [InlineData("anonymous-group-map-controllers", "GET /mvc/permission (")]
    [InlineData("anonymous-base-controller", "GET /mvc/derived (")]
    [InlineData("anonymous-controller-over-authorized-base", null)]
    [InlineData("anonymous-action-in-authorized-map-controllers", null)]
    [InlineData("three-level-anonymous-mid-override", "GET /mvc/override-voided (")]
    [InlineData("three-level-authorize-mid-override-under-anonymous-base", "GET /mvc/override-mid-voided (")]
    [InlineData("three-level-authorize-mid-override-opened-by-leaf", null)]
    [InlineData("generic-base-anonymous-mid-override", "GET /mvc/generic-override-voided (")]
    [InlineData("non-overridden-action", null)]
    [InlineData("new-hiding-action-over-anonymous-base-method", null)]
    public async Task should_apply_allow_anonymous_by_scope_on_controller_actions(string shape, string? failingEndpoint)
    {
        // given
        await using var app = await _StartAsync(
            controllers: shape switch
            {
                "anonymous-controller" => [typeof(AnonymousControllerWithPermissionAction)],
                "anonymous-base-controller" => [typeof(PermissionOverAnonymousBaseController)],
                "anonymous-controller-over-authorized-base" => [typeof(AnonymousOverPermissionBaseController)],
                "three-level-anonymous-mid-override" => [typeof(LeafOverrideWithPermissionController)],
                "three-level-authorize-mid-override-under-anonymous-base" =>
                [
                    typeof(LeafPassThroughOverAuthorizedMidController),
                ],
                "three-level-authorize-mid-override-opened-by-leaf" => [typeof(LeafOpenOverAuthorizedMidController)],
                "generic-base-anonymous-mid-override" => [typeof(GenericLeafOverrideController)],
                "non-overridden-action" => [typeof(NonOverriddenPermissionController)],
                "new-hiding-action-over-anonymous-base-method" => [typeof(NewHidingPermissionController)],
                "anonymous-map-controllers" or "anonymous-group-map-controllers" =>
                [
                    typeof(PermissionActionController),
                ],
                _ => [typeof(AnonymousActionController)],
            },
            mapControllers: shape switch
            {
                "anonymous-map-controllers" => routes => routes.MapControllers().AllowAnonymous(),
                "anonymous-group-map-controllers" => routes => routes.MapGroup("").AllowAnonymous().MapControllers(),
                "anonymous-action-in-authorized-map-controllers" => routes =>
                    routes.MapControllers().RequireAuthorization(),
                _ => null,
            }
        );

        // when
        var act = () => EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);

        // then
        if (failingEndpoint is null)
        {
            await act.Should().NotThrowAsync();
            return;
        }

        (await act.Should().ThrowAsync<Exception>())
            .Which.Message.Should()
            .Contain("1 endpoint(s) declare none")
            .And.Contain(failingEndpoint)
            .And.Contain(
                "[AllowAnonymous] applied before it, by an outer scope or earlier on this endpoint, voids policy 'Orders.Edit'"
            );
    }

    [Theory]
    [InlineData("anonymous-controller-exempt", "GET /mvc/anonymous-exempt (", "voids [Authorize]; anonymous", false)]
    [InlineData("anonymous-controller-exempt", "GET /mvc/anonymous-exempt (", "voids [Authorize]; anonymous", true)]
    [InlineData(
        "anonymous-controller-roles",
        "GET /mvc/anonymous-roles (",
        "voids [Authorize(Roles = \"Admin\")]; anonymous",
        false
    )]
    [InlineData(
        "anonymous-base-bare-authorize",
        "GET /mvc/anonymous-base-bare (",
        "voids [Authorize]; anonymous",
        false
    )]
    public async Task should_fail_when_outer_allow_anonymous_voids_bare_or_role_authorize_on_controller_actions(
        string shape,
        string failingEndpoint,
        string expectedVoided,
        bool requirePermissionName
    )
    {
        // given
        await using var app = await _StartAsync(
            controllers: shape switch
            {
                "anonymous-controller-exempt" => [typeof(AnonymousControllerWithExemptAction)],
                "anonymous-controller-roles" => [typeof(AnonymousControllerWithRolesAction)],
                _ => [typeof(BareAuthorizeOverAnonymousBaseController)],
            }
        );

        // when
        var act = () =>
            EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services, options =>
                options.RequirePermissionName = requirePermissionName
            );

        // then
        (await act.Should().ThrowAsync<Exception>())
            .Which.Message.Should()
            .Contain("1 endpoint(s) declare none")
            .And.Contain(failingEndpoint)
            .And.Contain(expectedVoided);
    }

    [Fact]
    public async Task should_fail_naming_route_and_method_when_controller_action_has_only_bare_authorize()
    {
        // given
        await using var app = await _StartAsync(
            controllers: [typeof(DeclaredOrdersController), typeof(UndeclaredReportsController)]
        );

        // when
        var act = () => EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);

        // then
        var failure = (await act.Should().ThrowAsync<Exception>()).Which.Message;
        failure
            .Should()
            .Contain("2 endpoint(s) declare none")
            .And.Contain("POST /mvc/reports (")
            .And.Contain("GET /mvc/reports/summary (")
            .And.Contain("[Authorize] names no policy");
        failure.Should().NotContain("/mvc/orders");
    }

    [Theory]
    [InlineData("host")]
    [InlineData("basic")]
    [InlineData("api-key")]
    [InlineData("none")]
    public async Task should_pass_when_host_maps_the_headless_dashboard(string mode)
    {
        // given
        await using var app = await _StartAsync(
            app =>
            {
                app.MapPut("/orders/{id}", (int id) => id).RequireAuthorization(_Permission);
                app.MapHeadlessDashboard();
            },
            configure: services =>
            {
                services.AddDataProtection().UseEphemeralDataProtectionProvider();
                services.AddHeadlessDashboard(dashboard =>
                    _ = mode switch
                    {
                        "host" => dashboard.WithHostAuthentication(),
                        "basic" => dashboard.WithBasicAuth("ops", "a-long-dashboard-password"),
                        "api-key" => dashboard.WithApiKey("a-long-dashboard-api-key-value"),
                        _ => dashboard.WithNoAuth(),
                    }
                );
            }
        );

        // when
        var act = () => EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);

        // then
        await act.Should().NotThrowAsync();
        app.Services.GetRequiredService<EndpointDataSource>()
            .Endpoints.OfType<RouteEndpoint>()
            .Should()
            .Contain(endpoint => endpoint.RoutePattern.RawText!.StartsWith("/headless/api/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_throw_when_endpoint_names_policy_and_host_registers_no_authorization()
    {
        // given
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapGet("/reports", () => "reports").RequireAuthorization(_Permission);
        await app.StartAsync(AbortToken);

        // when
        var act = () => EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain(nameof(IAuthorizationPolicyProvider));
    }

    [Fact]
    public async Task should_fail_when_host_lists_no_endpoints()
    {
        // given — the endpoints are mapped but the host never started, so routing has not collected them.
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        app.MapGet("/reports", () => "reports");

        // when
        var act = () => EndpointPermissionAssertions.ShouldDeclarePermissionOnEveryEndpointAsync(app.Services);

        // then
        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("lists none");
    }

    private static async Task<WebApplication> _StartAsync(
        Action<WebApplication>? map = null,
        Type[]? controllers = null,
        Action<IServiceCollection>? configure = null,
        Func<IEndpointRouteBuilder, ControllerActionEndpointConventionBuilder>? mapControllers = null
    )
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        var definitions = Substitute.For<IPermissionDefinitionManager>();
        definitions
            .FindAsync(_Permission, Arg.Any<CancellationToken>())
            .Returns(new PermissionGroupDefinition("Orders").AddChild(Permission.FromRuntimeName(_Permission)));

        builder.Services.AddAuthorizationBuilder().AddPolicy(_RegisteredPolicy, policy => policy.RequireRole("admin"));
        builder.Services.AddSingleton(definitions);
        builder.Services.AddSingleton<IAuthorizationPolicyProvider, PermissionPolicyProvider>();

        if (controllers is not null)
        {
            builder
                .Services.AddControllers()
                .ConfigureApplicationPartManager(manager =>
                {
                    manager.ApplicationParts.Clear();
                    manager.FeatureProviders.Add(new FixedControllers(controllers));
                });
        }

        configure?.Invoke(builder.Services);

        var app = builder.Build();

        try
        {
            map?.Invoke(app);

            if (controllers is not null)
            {
                (mapControllers ?? (routes => routes.MapControllers()))(app);
            }

            await app.StartAsync(AbortToken);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }

    private sealed class OperatorRequirementData : IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements() => [new RolesAuthorizationRequirement(["ops"])];
    }

    private sealed class FixedControllers(Type[] controllers) : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            foreach (var controller in controllers)
            {
                feature.Controllers.Add(controller.GetTypeInfo());
            }
        }
    }

    [Route("mvc/orders")]
    [Authorize]
    public sealed class DeclaredOrdersController : ControllerBase
    {
        [HttpPut("{id:int}")]
        [Authorize(_Permission)]
        public int Edit(int id) => id;

        [HttpGet("admin")]
        [Authorize(_RegisteredPolicy)]
        public string Admin() => "admin";

        [HttpGet("public")]
        [AllowAnonymous]
        public string Public() => "public";

        [HttpGet("mine")]
        [ExemptFromPermissions("every signed-in user lists their own orders")]
        public string Mine() => "mine";
    }

    [Route("mvc/anonymous")]
    [AllowAnonymous]
    public sealed class AnonymousControllerWithPermissionAction : ControllerBase
    {
        [HttpGet]
        [Authorize(_Permission)]
        public string Get() => "anonymous";
    }

    [AllowAnonymous]
    public abstract class AnonymousBaseController : ControllerBase;

    [Route("mvc/derived")]
    [Authorize(_Permission)]
    public sealed class PermissionOverAnonymousBaseController : AnonymousBaseController
    {
        [HttpGet]
        public string Get() => "derived";
    }

    [Authorize(_Permission)]
    public abstract class PermissionBaseController : ControllerBase;

    [Route("mvc/derived-open")]
    [AllowAnonymous]
    public sealed class AnonymousOverPermissionBaseController : PermissionBaseController
    {
        [HttpGet]
        public string Get() => "derived-open";
    }

    [Route("mvc/permission")]
    public sealed class PermissionActionController : ControllerBase
    {
        [HttpGet]
        [Authorize(_Permission)]
        public string Get() => "permission";
    }

    [Route("mvc/open")]
    public sealed class AnonymousActionController : ControllerBase
    {
        [HttpGet]
        [AllowAnonymous]
        public string Get() => "open";
    }

    [Route("mvc/reports")]
    [Authorize]
    public sealed class UndeclaredReportsController : ControllerBase
    {
        [HttpPost]
        public string Create() => "created";

        [HttpGet("summary")]
        public string Summary() => "summary";

        [HttpGet("admin")]
        [Authorize(_RegisteredPolicy)]
        public string Admin() => "admin";
    }

    public abstract class GrandBaseOverrideController : ControllerBase
    {
        public virtual string Get() => "grand";
    }

    public abstract class MidAnonymousOverrideController : GrandBaseOverrideController
    {
        [AllowAnonymous]
        public override string Get() => "mid";
    }

    [Route("mvc/override-voided")]
    public sealed class LeafOverrideWithPermissionController : MidAnonymousOverrideController
    {
        [HttpGet]
        [Authorize(_Permission)]
        public override string Get() => "leaf";
    }

    public abstract class GrandAnonymousOverrideController : ControllerBase
    {
        [AllowAnonymous]
        public virtual string Get() => "grand";
    }

    public abstract class MidAuthorizedOverrideController : GrandAnonymousOverrideController
    {
        [Authorize(_Permission)]
        public override string Get() => "mid";
    }

    [Route("mvc/override-mid-voided")]
    public sealed class LeafPassThroughOverAuthorizedMidController : MidAuthorizedOverrideController
    {
        [HttpGet]
        public override string Get() => "leaf";
    }

    public abstract class MidAuthorizedOverPlainGrandController : GrandBaseOverrideController
    {
        [Authorize(_Permission)]
        public override string Get() => "mid";
    }

    [Route("mvc/override-mid-opened")]
    public sealed class LeafOpenOverAuthorizedMidController : MidAuthorizedOverPlainGrandController
    {
        [HttpGet]
        [AllowAnonymous]
        public override string Get() => "leaf";
    }

    public abstract class GenericGrandBaseController<T> : ControllerBase
    {
        public virtual string Get() => typeof(T).Name;
    }

    public abstract class GenericMidAnonymousController<T> : GenericGrandBaseController<T>
    {
        [AllowAnonymous]
        public override string Get() => typeof(T).Name;
    }

    [Route("mvc/generic-override-voided")]
    public sealed class GenericLeafOverrideController : GenericMidAnonymousController<string>
    {
        [HttpGet]
        [Authorize(_Permission)]
        public override string Get() => "leaf";
    }

    [Route("mvc/non-overridden")]
    public sealed class NonOverriddenPermissionController : ControllerBase
    {
        [HttpGet]
        [Authorize(_Permission)]
        public string Get() => "plain";
    }

    public abstract class BaseAnonymousHidableController : ControllerBase
    {
        [AllowAnonymous]
        public string Get() => "base";
    }

    [Route("mvc/new-hiding")]
    public sealed class NewHidingPermissionController : BaseAnonymousHidableController
    {
        [HttpGet]
        [Authorize(_Permission)]
        public new string Get() => "derived";
    }

    [Route("mvc/anonymous-exempt")]
    [AllowAnonymous]
    public sealed class AnonymousControllerWithExemptAction : ControllerBase
    {
        [HttpGet]
        [Authorize]
        [ExemptFromPermissions("every signed-in user")]
        public string Get() => "exempt";
    }

    [Route("mvc/anonymous-roles")]
    [AllowAnonymous]
    public sealed class AnonymousControllerWithRolesAction : ControllerBase
    {
        [HttpGet]
        [Authorize(Roles = "Admin")]
        public string Get() => "roles";
    }

    [Route("mvc/anonymous-base-bare")]
    public sealed class BareAuthorizeOverAnonymousBaseController : AnonymousBaseController
    {
        [HttpGet]
        [Authorize]
        public string Get() => "bare";
    }
}
