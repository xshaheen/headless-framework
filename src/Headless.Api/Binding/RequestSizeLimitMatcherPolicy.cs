// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;

namespace Headless.Api;

/// <summary>
/// Completes ASP.NET Core's enforcement of <see cref="IRequestSizeLimitMetadata"/>, for Minimal API endpoints and MVC
/// actions alike.
/// </summary>
/// <remarks>
/// <para>
/// Routing applies the metadata to <see cref="IHttpMaxRequestBodySizeFeature"/> after it matches an endpoint. A server
/// without that feature, such as <c>TestServer</c>, or one whose body is already being read, leaves the limit
/// unapplied, so this policy bounds the body stream there. It does so while routing, where the server's own limit
/// takes effect, so a component that reads the body before the endpoint runs is bounded too.
/// </para>
/// <para>
/// A server enforces its limit only when the body is read. The endpoint is swapped for one that first refuses a declared
/// <c>Content-Length</c> over the limit, after authorization and before the handler runs. A matcher policy does both,
/// because it takes effect wherever the application places its middleware.
/// </para>
/// </remarks>
internal sealed class RequestSizeLimitMatcherPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    // One guarded endpoint per routed endpoint, built on first match; weak, so a rebuilt data source frees the old ones.
    private readonly ConditionalWeakTable<Endpoint, Endpoint> _guarded = [];

    // After every policy that chooses or wraps an endpoint, so the size check is the outermost one.
    public override int Order => 10_002;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
    {
        for (var index = 0; index < endpoints.Count; index++)
        {
            var endpoint = endpoints[index];

            // A dynamic endpoint carries its target's metadata only once it is replaced.
            if (
                _Limit(endpoint) is not null
                || endpoint.Metadata.GetMetadata<IDynamicEndpointMetadata>() is { IsDynamic: true }
            )
            {
                return true;
            }
        }

        return false;
    }

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        var bodyBounded = false;

        for (var index = 0; index < candidates.Count; index++)
        {
            if (!candidates.IsValidCandidate(index))
            {
                continue;
            }

            var candidate = candidates[index];

            if (candidate.Endpoint is not RouteEndpoint { RequestDelegate: not null } route)
            {
                continue;
            }

            if (_Limit(route) is not { } limit)
            {
                continue;
            }

            candidates.ReplaceEndpoint(index, _guarded.GetValue(route, _Guard), candidate.Values);

            // More than one valid candidate ends as an ambiguous match, so the first one decides.
            if (bodyBounded)
            {
                continue;
            }

            bodyBounded = true;

            if (httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is null or { IsReadOnly: true })
            {
                httpContext.Request.Body = new RequestSizeLimitStream(httpContext.Request.Body, limit);
            }
        }

        return Task.CompletedTask;
    }

    private static long? _Limit(Endpoint endpoint)
    {
        return endpoint.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize;
    }

    private static Endpoint _Guard(Endpoint endpoint)
    {
        var route = (RouteEndpoint)endpoint;
        var next = route.RequestDelegate!;
        var limit = _Limit(route)!.Value;

        return new RouteEndpoint(
            context =>
            {
                // The server's value wins when it has one: middleware may have changed it for this request.
                var effective = context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { } feature
                    ? feature.MaxRequestBodySize
                    : limit;

                return context.Request.ContentLength > effective
                    ? Task.FromException(RequestSizeLimitStream.TooLarge(effective.Value))
                    : next(context);
            },
            route.RoutePattern,
            route.Order,
            route.Metadata,
            route.DisplayName
        );
    }
}
