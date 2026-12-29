// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Headless.Api;
using Headless.OpenApi;
using Headless.Permissions;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;

namespace Tests;

/// <summary>Documents the policies and limiters that apply to an endpoint without appearing in its metadata.</summary>
public sealed class AuthorizationPolicyDocumentTests : TestBase
{
    private static Task<JsonNode> _GetDocumentAsync(Action<IServiceCollection> configure) =>
        OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                configure(builder.Services);
                builder.Services.AddHeadlessOpenApi();
            },
            app =>
            {
                app.MapGet("/plain", () => TypedResults.Ok("plain"));
                app.MapGet("/anonymous", () => TypedResults.Ok("anonymous")).AllowAnonymous();
                app.MapGet("/optional-tenant", () => TypedResults.Ok("optional")).AllowMissingTenant();
                app.MapGet("/authorized", () => TypedResults.Ok("authorized")).RequireAuthorization();
                app.MapGet("/unlimited", () => TypedResults.Ok("unlimited")).DisableRateLimiting();
                app.MapGet("/requirement-data", () => TypedResults.Ok("requirement-data"))
                    .WithMetadata(new RequireAuditScopeAttribute());
            },
            "v1",
            AbortToken
        );

    [Fact]
    public async Task should_document_the_fallback_policy_on_endpoints_without_authorization_metadata()
    {
        var document = await _GetDocumentAsync(services =>
            services.Configure<AuthorizationOptions>(options =>
                options.FallbackPolicy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .AddRequirements(new TenantRequirement())
                    .Build()
            )
        );

        var plain = document.Operation("/plain", "get");
        _ResponseCodes(plain).Should().Equal("200", "401", "403", "404", "409", "422");
        plain["security"]!.ToJsonString().Should().Be("""[{"Bearer":[]}]""");
        plain["responses"]!["403"]!["content"]!["application/problem+json"]!["examples"]!
            .AsObject()
            .Select(x => x.Key)
            .Should()
            .Equal("forbidden", "tenantRequired");

        // Requirement data adds to the fallback policy; it does not replace it.
        document.Operation("/requirement-data", "get")["responses"]!["403"]!["content"]!["application/problem+json"]![
            "examples"
        ]!
            .AsObject()
            .Select(x => x.Key)
            .Should()
            .Equal("forbidden", "tenantRequired");

        // The handler lets AllowMissingTenant endpoints through, so only authentication can still fail.
        _ResponseCodes(document.Operation("/optional-tenant", "get"))
            .Should()
            .Equal("200", "401", "404", "409", "422");

        var anonymous = document.Operation("/anonymous", "get");
        _ResponseCodes(anonymous).Should().Equal("200", "404", "409", "422");
        anonymous["security"].Should().BeNull();

        // A bare RequireAuthorization() takes the default policy instead, which only authenticates.
        _ResponseCodes(document.Operation("/authorized", "get")).Should().Equal("200", "401", "404", "409", "422");
    }

    [Fact]
    public async Task should_document_the_default_policy_of_a_bare_authorization_requirement()
    {
        var document = await _GetDocumentAsync(services =>
            services.Configure<AuthorizationOptions>(options =>
                options.DefaultPolicy = new AuthorizationPolicyBuilder()
                    .RequireAuthenticatedUser()
                    .AddRequirements(new TenantRequirement())
                    .Build()
            )
        );

        var authorized = document.Operation("/authorized", "get");
        _ResponseCodes(authorized).Should().Equal("200", "401", "403", "404", "409", "422");
        authorized["responses"]!["403"]!["content"]!["application/problem+json"]!["examples"]!["tenantRequired"]![
            "value"
        ]!["error"]!
            .ToJsonString()
            .Should()
            .Be("""{"code":"g:tenant_required","message":"This operation requires a tenant, but none was set."}""");

        // No fallback policy: an endpoint without authorization metadata stays anonymous.
        _ResponseCodes(document.Operation("/plain", "get")).Should().Equal("200", "404", "409", "422");
        document.Operation("/plain", "get")["security"].Should().BeNull();
    }

    [Fact]
    public async Task should_document_the_global_limiter_rejection_with_the_configured_status()
    {
        var document = await _GetDocumentAsync(services =>
            services.AddRateLimiter(options =>
                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ =>
                    RateLimitPartition.GetNoLimiter("all")
                )
            )
        );

        // Without UseHeadlessProblemDetails() the native rejection status, 503, applies.
        var plain = document.Operation("/plain", "get");
        _ResponseCodes(plain).Should().Equal("200", "503", "404", "409", "422");
        ((string?)plain["responses"]!["503"]!["content"]!["application/problem+json"]!["schema"]!["$ref"])
            .Should()
            .Be("#/components/schemas/ServiceUnavailableProblemDetails");

        _ResponseCodes(document.Operation("/unlimited", "get")).Should().Equal("200", "404", "409", "422");
    }

    [Fact]
    public async Task should_document_authorization_requirement_data_as_able_to_challenge_and_forbid()
    {
        var document = await _GetDocumentAsync(_ => { });
        var operation = document.Operation("/requirement-data", "get");

        _ResponseCodes(operation).Should().Equal("200", "401", "403", "404", "409", "422");
        operation["security"]!.ToJsonString().Should().Be("""[{"Bearer":[]}]""");
    }

    [Fact]
    public async Task should_document_a_required_permission_as_able_to_forbid()
    {
        var edit = Permission.FromRuntimeName("Orders.Edit");
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                app.MapGet("/endpoint", () => TypedResults.Ok("ok")).RequirePermission(edit);
                var group = app.MapGroup("/group").RequirePermission(edit);
                group.MapGet("/member", () => TypedResults.Ok("ok"));
                group.MapGet("/public", () => TypedResults.Ok("ok")).AllowAnonymous();
                app.MapGet("/any-of", () => TypedResults.Ok("ok"))
                    .RequireAuthorization(policy =>
                        policy.AddRequirements(new PermissionsRequirement([edit], requiresAll: false))
                    );
            },
            "v1",
            AbortToken
        );

        foreach (var path in (string[])["/endpoint", "/group/member", "/any-of"])
        {
            _ResponseCodes(document.Operation(path, "get"))
                .Should()
                .Equal(["200", "401", "403", "404", "409", "422"], "{0} requires a permission", path);
        }

        _ResponseCodes(document.Operation("/group/public", "get")).Should().Equal("200", "404", "409", "422");
    }

    [Fact]
    public async Task should_select_the_policy_providers_schemes_for_mvc_and_minimal_endpoints()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder.Services.AddSingleton<IAuthorizationPolicyProvider, ReportPolicyProvider>();
                // The middleware authenticates the document request under the fallback policy even with AllowAnonymous.
                builder
                    .Services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, SecuritySchemeDiscoveryTests.PlainHandler>("ApiKey", _ =>
                    { });
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(ReportsController)))
                    );
                builder.Services.AddHeadlessOpenApi();
                builder.Services.ConfigureHeadlessOpenApi(options =>
                {
                    options.AddApiKeySecurity = true;
                    options.SecuritySchemes["Basic"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "basic",
                    };
                });
            },
            app =>
            {
                app.MapControllers().RequireAuthorization("reports.read");
                app.MapGet("/report", () => "ok").RequireAuthorization("reports.read");
                app.MapGet("/default", () => "ok").RequireAuthorization();
                app.MapGet("/fallback", () => "ok");
                app.MapGet("/public", () => "ok").RequireAuthorization("reports.read").AllowAnonymous();
            },
            "v1",
            AbortToken
        );

        document.Operation("/report", "get")["security"].ShouldBeJson("""[{"Basic":[]}]""");
        var mvc = document.Operation("/reports", "get");
        mvc["security"].ShouldBeJson("""[{"Basic":[]}]""");
        mvc["responses"]!["403"]!["content"]!["application/problem+json"]!["examples"]!
            ["tenantRequired"]
            .Should()
            .NotBeNull();
        document
            .Operation("/reports/export", "get")["security"]
            .ShouldBeJson("""[{"Bearer":["reader"]},{"Basic":["reader"]}]""");
        document.Operation("/default", "get")["security"].ShouldBeJson("""[{"Bearer":[]}]""");
        var fallback = document.Operation("/fallback", "get");
        fallback["security"].ShouldBeJson("""[{"ApiKey":[]}]""");
        _ResponseCodes(fallback).Should().Contain("401");
        document.Operation("/public", "get")["security"].Should().BeNull();
        document.Operation("/reports/public", "get")["security"].Should().BeNull();
        document.ShouldBeValidOpenApi("the provider's authentication schemes");
    }

    [Fact]
    public async Task should_combine_named_inline_and_explicit_schemes_without_offering_unrelated_components()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder
                    .Services.AddAuthorizationBuilder()
                    .AddPolicy("first", policy => policy.AddAuthenticationSchemes("ApiKey").RequireAuthenticatedUser())
                    .AddPolicy("second", policy =>
                        policy.AddAuthenticationSchemes("Bearer").RequireAuthenticatedUser()
                    );
                builder.Services.AddHeadlessOpenApi();
                builder.Services.ConfigureHeadlessOpenApi(options =>
                {
                    options.AddApiKeySecurity = true;
                    options.SecuritySchemes["Extra"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "basic",
                    };
                });
            },
            app =>
            {
                app.MapGet("/combined", () => "ok").RequireAuthorization("first", "second", "first");
                app.MapGet("/explicit", () => "ok")
                    .RequireAuthorization(
                        new AuthorizeAttribute { AuthenticationSchemes = " Extra , Bearer , Extra ", Roles = "reader" }
                    );
                app.MapGet("/inline", () => "ok")
                    .RequireAuthorization("first")
                    .RequireAuthorization(policy =>
                        policy.AddAuthenticationSchemes("Extra").RequireAuthenticatedUser()
                    );
                app.MapGet("/unmapped", () => "ok")
                    .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = "Other" });
            },
            "v1",
            AbortToken
        );

        document.Operation("/combined", "get")["security"].ShouldBeJson("""[{"ApiKey":[]},{"Bearer":[]}]""");
        document
            .Operation("/explicit", "get")["security"]
            .ShouldBeJson("""[{"Extra":["reader"]},{"Bearer":["reader"]}]""");
        document.Operation("/inline", "get")["security"].ShouldBeJson("""[{"ApiKey":[]},{"Extra":[]}]""");
        document.Operation("/unmapped", "get")["security"].Should().BeNull();
        document.ShouldBeValidOpenApi("the combined authentication schemes");
    }

    [Fact]
    public async Task should_let_the_selector_map_aliases_and_exclude_delegation_for_a_stricter_policy()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder
                    .Services.AddAuthorizationBuilder()
                    .AddPolicy("read", policy => policy.AddAuthenticationSchemes("Session").RequireAuthenticatedUser())
                    .AddPolicy("approve", policy => policy.RequireClaim("direct"));
                builder.Services.AddHeadlessOpenApi();
                builder.Services.ConfigureHeadlessOpenApi(options =>
                {
                    options.SecuritySchemes["Delegated"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer",
                    };
                    options.SecuritySchemeSelector = description =>
                    {
                        var policy = description.GetProperty<AuthorizationPolicy>();
                        policy.Should().NotBeNull();
                        policy.AuthenticationSchemes.Should().Equal("Session");
                        return policy
                            .Requirements.OfType<ClaimsAuthorizationRequirement>()
                            .Any(r => string.Equals(r.ClaimType, "direct", StringComparison.Ordinal))
                            ? ["Bearer"]
                            : ["Bearer", "Delegated"];
                    };
                });
            },
            app =>
            {
                app.MapGet("/read", () => "ok").RequireAuthorization("read");
                app.MapGet("/approve", () => "ok").RequireAuthorization("read", "approve");
                app.MapGet("/open", () => "ok").RequireAuthorization("read").AllowAnonymous();
            },
            "v1",
            AbortToken
        );

        document.Operation("/read", "get")["security"].ShouldBeJson("""[{"Bearer":[]},{"Delegated":[]}]""");
        document.Operation("/approve", "get")["security"].ShouldBeJson("""[{"Bearer":[]}]""");
        document.Operation("/open", "get")["security"].Should().BeNull();
    }

    [Fact]
    public async Task should_fail_generation_for_an_unknown_policy_on_a_protected_operation()
    {
        var generate = () =>
            OpenApiTestHost.GetDocumentAsync(
                builder => builder.Services.AddHeadlessOpenApi(),
                app => app.MapGet("/unknown", () => "ok").RequireAuthorization("missing"),
                "v1",
                AbortToken
            );

        await generate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*missing*");
    }

    [Fact]
    public async Task should_document_403_for_custom_authorization_requirement_data_and_inline_policy_requirements()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                app.MapGet("/custom-req-data", () => TypedResults.Ok("ok"))
                    .WithMetadata(new RequireCustomGateAttribute());
                app.MapGet("/custom-inline", () => TypedResults.Ok("ok"))
                    .RequireAuthorization(policy => policy.AddRequirements(new CustomGateRequirement()));
            },
            "v1",
            AbortToken
        );

        _ResponseCodes(document.Operation("/custom-req-data", "get")).Should().Contain("403");
        _ResponseCodes(document.Operation("/custom-inline", "get")).Should().Contain("403");
    }

    [Fact]
    public async Task should_omit_403_when_feature_check_is_disabled_unless_another_forbidding_requirement_applies()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder => builder.Services.AddHeadlessOpenApi(),
            app =>
            {
                app.MapGet("/feature-disabled-only", () => TypedResults.Ok("ok"))
                    .RequireAuthorization(policy =>
                        policy.AddRequirements(
                            new Headless.Features.FeatureRequirement(),
                            new Headless.Features.FeatureCheckDisabledRequirement()
                        )
                    );
                app.MapGet("/feature-disabled-with-other", () => TypedResults.Ok("ok"))
                    .RequireAuthorization(policy =>
                        policy.AddRequirements(
                            new Headless.Features.FeatureRequirement(),
                            new Headless.Features.FeatureCheckDisabledRequirement(),
                            new CustomGateRequirement()
                        )
                    );
            },
            "v1",
            AbortToken
        );

        _ResponseCodes(document.Operation("/feature-disabled-only", "get")).Should().NotContain("403");
        _ResponseCodes(document.Operation("/feature-disabled-with-other", "get")).Should().Contain("403");
    }

    [Fact]
    public async Task should_skip_all_mvc_authorize_filters_when_any_allow_anonymous_filter_is_present_regardless_of_order()
    {
        var services = new ServiceCollection().AddAuthorization().BuildServiceProvider();
        var authPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();

        // AllowAnonymousFilter before AuthorizeFilter: MVC skips all AuthorizeFilters regardless of order.
        var orderedDescription = TransformerContexts.Description("GET", "ordered");
        orderedDescription.ActionDescriptor.FilterDescriptors =
        [
            new Microsoft.AspNetCore.Mvc.Filters.FilterDescriptor(
                new Microsoft.AspNetCore.Mvc.Authorization.AllowAnonymousFilter(),
                Microsoft.AspNetCore.Mvc.Filters.FilterScope.Global
            ),
            new Microsoft.AspNetCore.Mvc.Filters.FilterDescriptor(
                new Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter(authPolicy),
                Microsoft.AspNetCore.Mvc.Filters.FilterScope.Action
            ),
        ];

        var customDescription = TransformerContexts.Description("GET", "custom");
        customDescription.ActionDescriptor.FilterDescriptors =
        [
            new Microsoft.AspNetCore.Mvc.Filters.FilterDescriptor(
                new Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter(authPolicy),
                Microsoft.AspNetCore.Mvc.Filters.FilterScope.Controller
            ),
            new Microsoft.AspNetCore.Mvc.Filters.FilterDescriptor(
                new CustomAllowAnonymousFilter(),
                Microsoft.AspNetCore.Mvc.Filters.FilterScope.Action
            ),
        ];

        (await EndpointAuthorization.ResolveAsync(orderedDescription, services)).Should().BeNull();
        (await EndpointAuthorization.ResolveAsync(customDescription, services)).Should().BeNull();
    }

    private static string[] _ResponseCodes(JsonNode operation) => operation["responses"]!.ExactStatusCodes();

    private sealed class ReportPolicyProvider : IAuthorizationPolicyProvider
    {
        public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName) =>
            Task.FromResult(
                string.Equals(policyName, "reports.read", StringComparison.Ordinal)
                    ? new AuthorizationPolicyBuilder("Basic")
                        .RequireAuthenticatedUser()
                        .AddRequirements(new TenantRequirement())
                        .Build()
                    : null
            );

        public Task<AuthorizationPolicy> GetDefaultPolicyAsync() =>
            Task.FromResult(new AuthorizationPolicyBuilder("Bearer").RequireAuthenticatedUser().Build());

        public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() =>
            Task.FromResult<AuthorizationPolicy?>(
                new AuthorizationPolicyBuilder("ApiKey").RequireAuthenticatedUser().Build()
            );
    }
}

[ApiController]
[Route("reports")]
internal sealed class ReportsController : ControllerBase
{
    [HttpGet]
    public string Get() => "ok";

    [HttpGet("export")]
    [Authorize(AuthenticationSchemes = "Bearer", Roles = "reader")]
    public string Export() => "ok";

    [HttpGet("public")]
    [AllowAnonymous]
    public string PublicReport() => "ok";
}

/// <summary>An attribute that carries its own requirement, which the authorization middleware enforces.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequireAuditScopeAttribute : Attribute, IAuthorizationRequirementData
{
    public IEnumerable<IAuthorizationRequirement> GetRequirements() =>
        [new ClaimsAuthorizationRequirement("scope", ["orders.audit"])];
}

internal sealed class CustomGateRequirement : IAuthorizationRequirement;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class RequireCustomGateAttribute : Attribute, IAuthorizationRequirementData
{
    public IEnumerable<IAuthorizationRequirement> GetRequirements() => [new CustomGateRequirement()];
}

internal sealed class CustomAllowAnonymousFilter : Microsoft.AspNetCore.Mvc.Authorization.IAllowAnonymousFilter;
