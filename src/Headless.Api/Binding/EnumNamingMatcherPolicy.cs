// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Serializer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace Headless.Api;

/// <summary>
/// Lets a Minimal API endpoint bind an enum outside the body by the host's <see cref="EnumNaming"/>, and answers 400
/// for a value the naming does not know.
/// </summary>
/// <remarks>
/// <para>
/// ASP.NET Core parses such an enum with <c>Enum.TryParse</c> and offers no way to change that, and no endpoint filter
/// runs before binding. Routing sees every endpoint, so while it builds its graph the policy swaps each one that binds
/// an enum for an endpoint that first rewrites the enum values to the member names <c>Enum.TryParse</c> reads. The swap
/// keeps the metadata, so authorization, CORS, and the OpenAPI document see the same endpoint. An endpoint marked with
/// <see cref="IDynamicEndpointMetadata"/> may be replaced for each request, so it is swapped then. An MVC action binds
/// through <see cref="EnumNamingModelBinder"/> instead.
/// </para>
/// <para>Without a naming the policy applies to no endpoint and routing skips it.</para>
/// </remarks>
internal sealed class EnumNamingMatcherPolicy(EnumNaming? naming = null)
    : MatcherPolicy,
        INodeBuilderPolicy,
        IEndpointSelectorPolicy
{
    // One endpoint per routed endpoint, itself when it binds no enum; weak, so a rebuilt data source frees the old ones.
    private readonly ConditionalWeakTable<Endpoint, Endpoint> _endpoints = [];

    // After every policy that chooses between endpoints; this one only wraps the endpoint they leave.
    public override int Order => 10_001;

    // An earlier selector may replace a dynamic candidate, so the graph cannot hold the endpoint to swap.
    bool IEndpointSelectorPolicy.AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) =>
        naming is not null && ContainsDynamicEndpoints(endpoints);

    bool INodeBuilderPolicy.AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        if (naming is null || ContainsDynamicEndpoints(endpoints))
        {
            return false;
        }

        for (var index = 0; index < endpoints.Count; index++)
        {
            if (!ReferenceEquals(_Get(endpoints[index]), endpoints[index]))
            {
                return true;
            }
        }

        return false;
    }

    // One unconditional edge with every candidate in order; without a selector policy routing keeps its fast path.
    public IReadOnlyList<PolicyNodeEdge> GetEdges(IReadOnlyList<Endpoint> endpoints) =>
        [new PolicyNodeEdge("Enum naming", endpoints.Select(_Get).ToArray())];

    public PolicyJumpTable BuildJumpTable(int exitDestination, IReadOnlyList<PolicyJumpTableEdge> edges) =>
        new StaticDestination(edges[0].Destination);

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        for (var index = 0; index < candidates.Count; index++)
        {
            if (!candidates.IsValidCandidate(index))
            {
                continue;
            }

            var candidate = candidates[index];
            var endpoint = _Get(candidate.Endpoint);

            if (!ReferenceEquals(endpoint, candidate.Endpoint))
            {
                candidates.ReplaceEndpoint(index, endpoint, candidate.Values);
            }
        }

        return Task.CompletedTask;
    }

    private Endpoint _Get(Endpoint endpoint) => _endpoints.GetValue(endpoint, _Wrap);

    private Endpoint _Wrap(Endpoint endpoint)
    {
        if (
            endpoint is not RouteEndpoint { RequestDelegate: { } next } route
            || route.Metadata.GetMetadata<ActionDescriptor>() is not null
            || route.Metadata.GetMetadata<MethodInfo>() is not { } method
        )
        {
            return endpoint;
        }

        var formLoops = new List<RequestEnumFormLoop>();
        var values = RequestEnumValue.Collect(
            method,
            route.RoutePattern,
            route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods,
            formLoops
        );

        return values.Count == 0
            ? endpoint
            : new RouteEndpoint(
                new EnumNamingRequestRewriter(naming!, values, formLoops, next).InvokeAsync,
                route.RoutePattern,
                route.Order,
                route.Metadata,
                route.DisplayName
            );
    }

    private sealed class StaticDestination(int destination) : PolicyJumpTable
    {
        public override int GetDestination(HttpContext httpContext) => destination;
    }
}
