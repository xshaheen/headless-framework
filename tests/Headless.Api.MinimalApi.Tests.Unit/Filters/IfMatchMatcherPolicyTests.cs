// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Api.Resources;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Filters;

/// <summary>
/// Pins that an endpoint or controller action carrying <see cref="RequireIfMatchAttribute"/> only as metadata gets the
/// If-Match check, and that an endpoint already checked by <c>RequireIfMatch()</c> is left alone.
/// </summary>
public sealed class IfMatchMatcherPolicyTests : TestBase
{
    [Fact]
    public async Task should_answer_428_when_a_metadata_only_endpoint_receives_no_if_match()
    {
        await using var services = _CreateServices();
        var endpoint = _Map(services, endpoints =>
            endpoints.MapPut("/orders", _Handler).WithMetadata(new RequireIfMatchAttribute())
        );
        var context = MinimalApiTestHost.CreateHttpContext(services);

        var guarded = await _MatchAsync(context, endpoint);
        await guarded.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
        var body = await MinimalApiTestHost.ReadJsonAsync(context, AbortToken);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(GeneralErrors.Codes.IfMatchRequired);
    }

    [Fact]
    public async Task should_run_the_handler_with_the_tag_when_a_metadata_only_endpoint_receives_a_valid_if_match()
    {
        await using var services = _CreateServices();
        var endpoint = _Map(services, endpoints =>
            endpoints.MapPut("/orders", _Handler).WithMetadata(new RequireIfMatchAttribute())
        );
        var context = MinimalApiTestHost.CreateHttpContext(services);
        context.Request.Method = HttpMethods.Put;
        context.Request.Headers.IfMatch = "\"revision-42\"";

        var guarded = await _MatchAsync(context, endpoint);
        await guarded.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        (await reader.ReadToEndAsync(AbortToken)).Should().Be("revision-42");
    }

    // The route group, the endpoint, and the handler attribute all reach the same metadata collection.
    [Fact]
    public void should_apply_to_an_endpoint_whose_requirement_comes_from_its_group_or_handler()
    {
        using var services = _CreateServices();
        var policy = new IfMatchMatcherPolicy();

        var fromGroup = _Map(services, endpoints =>
            endpoints.MapGroup("/group").WithMetadata(new RequireIfMatchAttribute()).MapPut("/", _Handler)
        );
        var fromHandler = _Map(services, endpoints =>
            endpoints.MapPut("/handler", [RequireIfMatch] (IIfMatchContext ifMatch) => _Handler(ifMatch))
        );

        policy.AppliesToEndpoints([fromGroup]).Should().BeTrue();
        policy.AppliesToEndpoints([fromHandler]).Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_an_endpoint_that_require_if_match_already_checks()
    {
        await using var services = _CreateServices();
        var endpoint = _Map(services, endpoints => endpoints.MapPut("/orders", _Handler).RequireIfMatch());
        var policy = new IfMatchMatcherPolicy();
        var candidates = _Candidates(endpoint);

        await policy.ApplyAsync(MinimalApiTestHost.CreateHttpContext(services), candidates);

        policy.AppliesToEndpoints([endpoint]).Should().BeFalse();
        candidates[0].Endpoint.Should().BeSameAs(endpoint);
    }

    [Fact]
    public void should_leave_an_endpoint_without_the_requirement()
    {
        var policy = new IfMatchMatcherPolicy();

        policy.AppliesToEndpoints([_RouteEndpoint()]).Should().BeFalse();
    }

    // No filter checks an action, so the attribute would document a 428 the action never answers.
    [Fact]
    public async Task should_answer_428_when_a_controller_action_with_the_requirement_receives_no_if_match()
    {
        await using var services = _CreateServices();
        var action = _RouteEndpoint(new RequireIfMatchAttribute(), new ActionDescriptor());
        var context = MinimalApiTestHost.CreateHttpContext(services);

        var guarded = await _MatchAsync(context, action);
        await guarded.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
    }

    // A MapControllers() convention comes last in the endpoint's metadata, so the last attribute alone would win over
    // the action's own.
    [Fact]
    public async Task should_follow_the_action_attribute_over_a_stricter_convention()
    {
        await using var services = _CreateServices();
        var own = new RequireIfMatchAttribute { AllowCreateOnly = true };
        var action = _RouteEndpoint(
            own,
            new ActionDescriptor { EndpointMetadata = [own] },
            new RequireIfMatchAttribute()
        );
        var context = MinimalApiTestHost.CreateHttpContext(services);
        context.Request.Headers.IfNoneMatch = "*";

        var guarded = await _MatchAsync(context, action);
        await guarded.RequestDelegate!(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    public async Task should_reuse_one_guarded_endpoint_and_skip_invalid_candidates()
    {
        await using var services = _CreateServices();
        var endpoint = _Map(services, endpoints =>
            endpoints.MapPut("/orders", _Handler).WithMetadata(new RequireIfMatchAttribute())
        );
        var policy = new IfMatchMatcherPolicy();
        var first = _Candidates(endpoint);
        var second = _Candidates(endpoint);
        var invalid = _Candidates(endpoint);
        invalid.SetValidity(0, value: false);
        var context = MinimalApiTestHost.CreateHttpContext(services);

        await policy.ApplyAsync(context, first);
        await policy.ApplyAsync(context, second);
        await policy.ApplyAsync(context, invalid);

        first[0].Endpoint.Should().NotBeSameAs(endpoint).And.BeSameAs(second[0].Endpoint);
        first[0].Endpoint!.Metadata.GetMetadata<IfMatchEnforcedMetadata>().Should().NotBeNull();
        policy.AppliesToEndpoints([first[0].Endpoint!]).Should().BeFalse();
        invalid[0].Endpoint.Should().BeSameAs(endpoint);
    }

    [Fact]
    public void should_register_the_policy_once_however_often_the_concurrency_services_are_added()
    {
        var services = new ServiceCollection();

        services.AddHeadlessMinimalApiEntityTagConcurrency();
        services.AddHeadlessMinimalApiEntityTagConcurrency(_ => { });

        services
            .Where(descriptor => descriptor.ServiceType == typeof(MatcherPolicy))
            .Should()
            .ContainSingle()
            .Which.ImplementationType.Should()
            .Be<IfMatchMatcherPolicy>();
    }

    private static string _Handler(IIfMatchContext ifMatch) => ifMatch.EntityTag?.OpaqueValue ?? "unchecked";

    private static ServiceProvider _CreateServices()
    {
        return MinimalApiTestHost.CreateServices(services => services.AddHeadlessMinimalApiEntityTagConcurrency());
    }

    private static RouteEndpoint _Map(IServiceProvider services, Action<IEndpointRouteBuilder> map)
    {
        var endpoints = new TestEndpointRouteBuilder(services);
        map(endpoints);

        return MinimalApiTestHost.SingleEndpoint(endpoints);
    }

    private static async Task<RouteEndpoint> _MatchAsync(HttpContext context, Endpoint endpoint)
    {
        var candidates = _Candidates(endpoint);
        await new IfMatchMatcherPolicy().ApplyAsync(context, candidates);

        return candidates[0].Endpoint.Should().BeOfType<RouteEndpoint>().Subject;
    }

    private static CandidateSet _Candidates(Endpoint endpoint) =>
        new(
            [endpoint],
            [
                [],
            ],
            [0]
        );

    private static RouteEndpoint _RouteEndpoint(params object[] metadata)
    {
        return new RouteEndpoint(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/action"),
            order: 0,
            new EndpointMetadataCollection(metadata),
            displayName: null
        );
    }
}
