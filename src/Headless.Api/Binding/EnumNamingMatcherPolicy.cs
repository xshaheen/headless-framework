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
/// runs before binding. Routing sees every endpoint, so the policy swaps the matched one for an endpoint that first
/// rewrites the enum values to the member names <c>Enum.TryParse</c> reads. The swap keeps the metadata, so
/// authorization, CORS, and the OpenAPI document see the same endpoint. An MVC action binds through
/// <see cref="EnumNamingModelBinder"/> instead.
/// </para>
/// <para>Without a naming the policy applies to no endpoint and routing skips it.</para>
/// </remarks>
internal sealed class EnumNamingMatcherPolicy(EnumNaming? naming = null) : MatcherPolicy, IEndpointSelectorPolicy
{
    // One endpoint per routed endpoint, itself when it binds no enum; weak, so a rebuilt data source frees the old ones.
    private readonly ConditionalWeakTable<Endpoint, Endpoint> _endpoints = [];

    // After every policy that chooses between endpoints; this one only wraps the endpoint they leave.
    public override int Order => 10_001;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        if (naming is null)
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

        var values = RequestEnumValue.Collect(
            method,
            route.RoutePattern,
            route.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods
        );

        return values.Count == 0
            ? endpoint
            : new RouteEndpoint(
                new EnumNamingRequestRewriter(naming!, values, next).InvokeAsync,
                route.RoutePattern,
                route.Order,
                route.Metadata,
                route.DisplayName
            );
    }
}
