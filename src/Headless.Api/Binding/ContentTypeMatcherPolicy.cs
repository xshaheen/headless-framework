// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace Headless.Api;

/// <summary>
/// Lets authorization, CORS, and rate limiting run before a request is refused for its content type.
/// </summary>
/// <remarks>
/// <para>
/// ASP.NET Core refuses an unaccepted content type while it routes: it selects a 415 endpoint that carries no metadata,
/// so nothing after routing knows the endpoint was protected and an anonymous caller learns what it accepts. While
/// routing builds its graph, this policy swaps each endpoint that declares content types for one that does not declare
/// them to routing and makes the same check itself, after the middleware that reads the endpoint. The API document is
/// written from the endpoint data source, not from the graph, so it still lists the content types.
/// </para>
/// <para>
/// Two kinds of endpoint keep ASP.NET Core's order. Endpoints that only their content type tells apart stay as they
/// are, because routing has to choose between them. An MVC action and an endpoint marked with
/// <see cref="IDynamicEndpointMetadata"/> do too.
/// </para>
/// </remarks>
internal sealed class ContentTypeMatcherPolicy : MatcherPolicy, INodeBuilderPolicy
{
    // One endpoint per routed endpoint, itself when it declares no content type; weak, so a rebuilt data source frees
    // the old ones.
    private readonly ConditionalWeakTable<Endpoint, Endpoint> _endpoints = [];

    // Just before ASP.NET Core's own content-type policy, which leaves an endpoint without content types alone.
    public override int Order => -101;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        for (var index = 0; index < endpoints.Count; index++)
        {
            if (!ReferenceEquals(_Get(endpoints, index), endpoints[index]))
            {
                return true;
            }
        }

        return false;
    }

    // One unconditional edge with every candidate in order: this policy chooses nothing.
    public IReadOnlyList<PolicyNodeEdge> GetEdges(IReadOnlyList<Endpoint> endpoints)
    {
        var swapped = new Endpoint[endpoints.Count];

        for (var index = 0; index < swapped.Length; index++)
        {
            swapped[index] = _Get(endpoints, index);
        }

        return [new PolicyNodeEdge("Content type after authorization", swapped)];
    }

    public PolicyJumpTable BuildJumpTable(int exitDestination, IReadOnlyList<PolicyJumpTableEdge> edges) =>
        new StaticDestination(edges[0].Destination);

    private Endpoint _Get(IReadOnlyList<Endpoint> endpoints, int index)
    {
        var endpoint = endpoints[index];
        var swapped = _endpoints.GetValue(endpoint, _Wrap);

        return ReferenceEquals(swapped, endpoint) || _IsChosenByContentType(endpoints, index) ? endpoint : swapped;
    }

    private static Endpoint _Wrap(Endpoint endpoint)
    {
        if (
            endpoint is not RouteEndpoint { RequestDelegate: { } next } route
            || route.Metadata.GetMetadata<IAcceptsMetadata>() is not { ContentTypes.Count: > 0 } accepts
            || route.Metadata.GetMetadata<ActionDescriptor>() is not null
            || route.Metadata.GetMetadata<IDynamicEndpointMetadata>() is { IsDynamic: true }
        )
        {
            return endpoint;
        }

        return new RouteEndpoint(
            new ContentTypeCheck(accepts.ContentTypes, next).InvokeAsync,
            route.RoutePattern,
            route.Order,
            new EndpointMetadataCollection(route.Metadata.Where(static item => item is not IAcceptsMetadata)),
            route.DisplayName
        );
    }

    // Two endpoints of one node with the same order and precedence match the same URLs, whatever their route parameters
    // are called. When their methods meet and their content types differ, the content type is what chooses between them.
    private static bool _IsChosenByContentType(IReadOnlyList<Endpoint> endpoints, int index)
    {
        var endpoint = (RouteEndpoint)endpoints[index];

        for (var other = 0; other < endpoints.Count; other++)
        {
            if (
                other != index
                && endpoints[other] is RouteEndpoint route
                && route.Order == endpoint.Order
                && route.RoutePattern.InboundPrecedence == endpoint.RoutePattern.InboundPrecedence
                && _MethodsMeet(route, endpoint)
                && !_AcceptSame(route, endpoint)
            )
            {
                return true;
            }
        }

        return false;
    }

    // Routing splits a node by method first, except beside a dynamic endpoint.
    private static bool _MethodsMeet(Endpoint left, Endpoint right)
    {
        var leftMethods = left.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
        var rightMethods = right.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;

        return leftMethods is not { Count: > 0 }
            || rightMethods is not { Count: > 0 }
            || leftMethods.Intersect(rightMethods, StringComparer.OrdinalIgnoreCase).Any();
    }

    private static bool _AcceptSame(Endpoint left, Endpoint right)
    {
        var leftTypes = left.Metadata.GetMetadata<IAcceptsMetadata>()?.ContentTypes ?? [];
        var rightTypes = right.Metadata.GetMetadata<IAcceptsMetadata>()?.ContentTypes ?? [];

        return leftTypes.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(rightTypes);
    }

    /// <summary>Makes ASP.NET Core's content-type check in front of an endpoint's own delegate.</summary>
    private sealed class ContentTypeCheck(IReadOnlyList<string> contentTypes, RequestDelegate next)
    {
        private readonly MediaType[] _accepted = [.. contentTypes.Select(static type => new MediaType(type))];

        public Task InvokeAsync(HttpContext context)
        {
            // Binding decides whether the body may be missing, so a request that declares no content type passes.
            if (context.Request.ContentType is { Length: > 0 } contentType && !_IsAccepted(contentType))
            {
                context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;

                return Task.CompletedTask;
            }

            return next(context);
        }

        // The type ASP.NET Core's routing compares with, as a public struct: it parses in place and allocates nothing.
        private bool _IsAccepted(string contentType)
        {
            var requested = new MediaType(contentType);

            foreach (var accepted in _accepted)
            {
                if (requested.IsSubsetOf(accepted))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class StaticDestination(int destination) : PolicyJumpTable
    {
        public override int GetDestination(HttpContext httpContext) => destination;
    }
}
