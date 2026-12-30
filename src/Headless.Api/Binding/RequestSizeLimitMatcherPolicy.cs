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
    private static readonly object _StreamFallbackLimitKey = new();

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
        for (var index = 0; index < candidates.Count; index++)
        {
            if (!candidates.IsValidCandidate(index))
            {
                continue;
            }

            var candidate = candidates[index];

            if (candidate.Endpoint is RouteEndpoint { RequestDelegate: not null } route && _Limit(route) is { } limit)
            {
                candidates.ReplaceEndpoint(index, _guarded.GetValue(route, _Guard), candidate.Values);

                if (httpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is null or { IsReadOnly: true })
                {
                    httpContext.Request.Body = new RequestSizeLimitStream(httpContext.Request.Body, limit);
                    httpContext.Items[_StreamFallbackLimitKey] = limit;
                }
            }

            // Routing picks the first valid candidate (tied best scores fail as ambiguous without running any
            // candidate). A lower-priority candidate behind it must never wrap Request.Body for the winning endpoint.
            break;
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
                var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();

                long? effective;
                if (
                    context.Items.TryGetValue(_StreamFallbackLimitKey, out var fallback)
                    && fallback is long fallbackLimit
                )
                {
                    // Routing could not apply the endpoint's limit to the feature (absent or read-only); enforce the
                    // stricter of the server's pre-routing limit and the endpoint's metadata limit.
                    effective = feature?.MaxRequestBodySize is { } serverLimit
                        ? Math.Min(serverLimit, fallbackLimit)
                        : fallbackLimit;
                }
                else
                {
                    // The server's value wins when it has one: middleware may have changed it for this request.
                    effective = feature is not null ? feature.MaxRequestBodySize : limit;
                }

                if (context.Request.ContentLength > effective)
                {
                    _AnnounceConnectionClose(context);

                    return Task.FromException(RequestSizeLimitStream.TooLarge(effective.Value));
                }

                return next(context);
            },
            route.RoutePattern,
            route.Order,
            route.Metadata,
            route.DisplayName
        );
    }

    // Kestrel closes an HTTP/1.x connection whose unread body is over the limit, but it announces the close only when
    // its own body reader refuses the request. Unannounced, a client may send its next request on the closing socket.
    private static void _AnnounceConnectionClose(HttpContext context)
    {
        var protocol = context.Request.Protocol;

        // HTTP/2 and HTTP/3 forbid connection-specific headers.
        if (context.Response.HasStarted || !(HttpProtocol.IsHttp11(protocol) || HttpProtocol.IsHttp10(protocol)))
        {
            return;
        }

        // Set when the response starts, so the header survives whatever catches the exception and clears the response.
        context.Response.OnStarting(
            static state =>
            {
                ((HttpContext)state).Response.Headers.Connection = "close";

                return Task.CompletedTask;
            },
            context
        );
    }
}
