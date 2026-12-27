// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Authentication;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class EndpointConventionDefaultPolicyTests : TestBase
{
    private const string _Staff = "StaffOnly";

    [Fact]
    public async Task should_apply_the_default_policy_beside_the_step_up_requirement()
    {
        var policy = await _GetEffectivePolicyAsync(app => app.MapGet("/", () => "ok").RequireStepUp());

        policy.Requirements.Should().ContainSingle(x => x is StepUpAuthorizationRequirement);
        _ClaimsOf(policy).Should().Equal("tenant_id");
        policy.AuthenticationSchemes.Should().Equal("Customer");
    }

    [Fact]
    public async Task should_apply_the_default_policy_beside_the_impersonation_requirement()
    {
        var policy = await _GetEffectivePolicyAsync(app => app.MapGet("/", () => "ok").RequireNonImpersonatedSession());

        policy.Requirements.Should().ContainSingle(x => x is DisallowImpersonationRequirement);
        _ClaimsOf(policy).Should().Equal("tenant_id");
    }

    [Fact]
    public async Task should_apply_the_default_policy_when_the_group_adds_one_requirement_and_the_endpoint_the_other()
    {
        var policy = await _GetEffectivePolicyAsync(app =>
            app.MapGroup("").RequireStepUp().MapGet("/", () => "ok").RequireNonImpersonatedSession()
        );

        policy.Requirements.Should().ContainSingle(x => x is StepUpAuthorizationRequirement);
        policy.Requirements.Should().ContainSingle(x => x is DisallowImpersonationRequirement);
        _ClaimsOf(policy).Should().Equal("tenant_id");
    }

    [Theory]
    [InlineData("named policy first")]
    [InlineData("named policy last")]
    [InlineData("named policy inside the group")]
    [InlineData("named policy on the group")]
    [InlineData("named policy on the controller")]
    [InlineData("inline policy first")]
    [InlineData("inline policy last")]
    public async Task should_accept_only_the_credentials_of_the_policy_the_endpoint_names(string shape)
    {
        // The default policy would let a customer's token reach an endpoint for staff.
        var policy = await _GetEffectivePolicyAsync(app =>
        {
            _ = shape switch
            {
                "named policy first" => app.MapGet("/", () => "ok").RequireAuthorization(_Staff).RequireStepUp(),
                "named policy last" => app.MapGet("/", () => "ok").RequireStepUp().RequireAuthorization(_Staff),
                "named policy inside the group" => app.MapGroup("")
                    .RequireStepUp()
                    .MapGet("/", () => "ok")
                    .RequireAuthorization(_Staff),
                "named policy on the group" => app.MapGroup("")
                    .RequireAuthorization(_Staff)
                    .MapGet("/", () => "ok")
                    .RequireStepUp(),
                "inline policy first" => app.MapGet("/", () => "ok")
                    .RequireAuthorization(_ConfigureStaff)
                    .RequireStepUp(),
                "inline policy last" => app.MapGet("/", () => "ok")
                    .RequireStepUp()
                    .RequireAuthorization(_ConfigureStaff),
                _ => (IEndpointConventionBuilder)app.MapControllers().RequireStepUp(),
            };
        });

        policy.Requirements.Should().ContainSingle(x => x is StepUpAuthorizationRequirement);
        _ClaimsOf(policy).Should().Equal("staff_id");
        policy.AuthenticationSchemes.Should().Equal("Staff");
    }

    private static void _ConfigureStaff(AuthorizationPolicyBuilder policy) =>
        policy.AddAuthenticationSchemes("Staff").RequireClaim("staff_id");

    private static IEnumerable<string> _ClaimsOf(AuthorizationPolicy policy) =>
        policy.Requirements.OfType<ClaimsAuthorizationRequirement>().Select(x => x.ClaimType);

    /// <summary>The policy ASP.NET Core evaluates for a request to the endpoint that <paramref name="map"/> maps.</summary>
    private static async Task<AuthorizationPolicy> _GetEffectivePolicyAsync(Action<IEndpointRouteBuilder> map)
    {
        var recorder = new RecordingResultHandler();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication().AddCookie("Customer").AddCookie("Staff");
        builder
            .Services.AddAuthorizationBuilder()
            .SetDefaultPolicy(new AuthorizationPolicyBuilder("Customer").RequireClaim("tenant_id").Build())
            .AddPolicy(_Staff, _ConfigureStaff);
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler>(recorder);
        builder
            .Services.AddControllers()
            .ConfigureApplicationPartManager(parts =>
            {
                parts.FeatureProviders.Clear();
                parts.FeatureProviders.Add(new StaffControllerOnly());
            });

        await using var app = builder.Build();
        app.UseAuthorization();
        map(app);
        await app.StartAsync(AbortToken);

        using var client = app.GetTestClient();
        using var response = await client.GetAsync(new Uri("/", UriKind.Relative), AbortToken);

        return recorder.Policy!;
    }

    [Authorize(_Staff)]
    public sealed class StaffController : ControllerBase
    {
        [HttpGet("/")]
        public string Get() => "ok";
    }

    private sealed class StaffControllerOnly : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(StaffController).GetTypeInfo());
    }

    private sealed class RecordingResultHandler : IAuthorizationMiddlewareResultHandler
    {
        public AuthorizationPolicy? Policy { get; private set; }

        public Task HandleAsync(
            RequestDelegate next,
            HttpContext context,
            AuthorizationPolicy policy,
            PolicyAuthorizationResult authorizeResult
        )
        {
            Policy = policy;

            return Task.CompletedTask;
        }
    }
}
