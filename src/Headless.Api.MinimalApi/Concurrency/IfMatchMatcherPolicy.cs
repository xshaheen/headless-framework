// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace Headless.Api;

/// <summary>
/// Checks <c>If-Match</c> on an endpoint that carries <see cref="RequireIfMatchAttribute"/> only as metadata: from
/// <c>WithMetadata(...)</c>, a route group, or the attribute on the handler method or the controller action.
/// </summary>
/// <remarks>
/// <para>
/// ASP.NET Core has no endpoint filter that applies to every endpoint, and a convention reaches only the endpoints of the
/// builder it is added to, so neither could cover an endpoint mapped straight on the application. Routing sees every
/// endpoint, so the policy swaps the matched endpoint for one whose request delegate validates the precondition first.
/// The swap keeps the endpoint's metadata, so authorization, CORS, and the OpenAPI document see the same endpoint.
/// </para>
/// <para>
/// The check runs after the authorization middleware and before the handler's arguments bind. An endpoint configured
/// with <c>RequireIfMatch(...)</c> already has its filter and is left alone.
/// </para>
/// </remarks>
internal sealed class IfMatchMatcherPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    // One guarded endpoint per routed endpoint, built on first match; weak, so a rebuilt data source frees the old ones.
    private readonly ConditionalWeakTable<Endpoint, Endpoint> _guarded = [];

    // After the built-in policies, which choose between endpoints by method, host, or content type; this one only wraps
    // the endpoint they leave.
    public override int Order => 10_000;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        for (var index = 0; index < endpoints.Count; index++)
        {
            if (_NeedsGuard(endpoints[index]))
            {
                return true;
            }
        }

        return false;
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        for (var index = 0; index < candidates.Count; index++)
        {
            if (!candidates.IsValidCandidate(index))
            {
                continue;
            }

            var candidate = candidates[index];

            if (_NeedsGuard(candidate.Endpoint))
            {
                candidates.ReplaceEndpoint(index, _guarded.GetValue(candidate.Endpoint, _Guard), candidate.Values);
            }
        }

        return Task.CompletedTask;
    }

    private static bool _NeedsGuard(Endpoint endpoint)
    {
        var metadata = endpoint.Metadata;

        return endpoint is RouteEndpoint { RequestDelegate: not null }
            && metadata.GetMetadata<RequireIfMatchAttribute>() is not null
            && metadata.GetMetadata<IfMatchEnforcedMetadata>() is null;
    }

    private static Endpoint _Guard(Endpoint endpoint)
    {
        var route = (RouteEndpoint)endpoint;
        var next = route.RequestDelegate!;
        // The rule the OpenAPI document follows: an action's own attribute beats a MapControllers() convention, which
        // comes later in the endpoint's metadata.
        var requirement = IfMatchRequirement.Resolve(
            route.Metadata.GetMetadata<ActionDescriptor>()?.EndpointMetadata ?? [],
            route.Metadata
        )!;

        return new RouteEndpoint(
            context =>
                IfMatchRequestValidator.Validate(context, requirement) is { } problem
                    ? TypedResults.Problem(problem).ExecuteAsync(context)
                    : next(context),
            route.RoutePattern,
            route.Order,
            new EndpointMetadataCollection([.. route.Metadata, IfMatchEnforcedMetadata.Instance]),
            route.DisplayName
        );
    }
}
