// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.Routing.Template;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Tus.Internal;

internal sealed class TusLogPathRedactor(IServiceProvider services) : ILogPathRedactor
{
    // Hosting logs a request before routing populates its route values, so the patterns (including route groups) come
    // from the endpoint list. Any traced HttpClient call can trigger a read, even while the host is still mapping
    // endpoints, so the routes are kept only for the list they were read from. Not Lazy<T>: it would keep a failed or
    // early read for the life of the process.
    private volatile RouteSnapshot? _snapshot;
    private EndpointDataSource? _source;

    public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
    {
        redacted = null;
        if (path.Length < 2 || path[0] != '/')
        {
            return false;
        }

        var end = path.AsSpan().TrimEnd('/');
        foreach (var route in _GetRoutes())
        {
            if (route.Matches(path, end.Length))
            {
                redacted = $"{end[..(end.LastIndexOf('/') + 1)]}***";
                return true;
            }
        }

        return false;
    }

    private Route[] _GetRoutes()
    {
        var snapshot = _snapshot;

        try
        {
            _source ??= services.GetService<EndpointDataSource>();
            if (_source is null)
            {
                return [];
            }

            // Routing builds a new list for every change. Its change token cannot stand in for the list: routing
            // publishes the new token before the new list, so a read between the two would pair it with the old one.
            var endpoints = _source.Endpoints;
            if (snapshot is null || !ReferenceEquals(snapshot.Endpoints, endpoints))
            {
                snapshot = new RouteSnapshot(endpoints, _ReadRoutes(endpoints));
                _snapshot = snapshot;
            }

            return snapshot.Routes;
        }
#pragma warning disable CA1031, ERP022 // Redaction must not fail the call it observes, and it runs inside the logging pipeline, so it cannot log; the next call reads again.
        catch (Exception)
        {
            return snapshot?.Routes ?? [];
        }
#pragma warning restore CA1031, ERP022
    }

    private static Route[] _ReadRoutes(IReadOnlyList<Endpoint> endpoints)
    {
        var routes = new List<Route>();
        foreach (var route in endpoints.OfType<RouteEndpoint>())
        {
            if (route.Metadata.GetMetadata<TusEndpointRegistration>() is null)
            {
                continue;
            }

            var matcher = new TemplateMatcher(new RouteTemplate(route.RoutePattern), []);
            var segments = route.RoutePattern.PathSegments;
            var literal =
                segments.Count > 1 && segments[^2].Parts is [RoutePatternLiteralPart part] ? "/" + part.Content : null;
            routes.Add(new Route(matcher, segments.Count, literal));
        }

        return [.. routes];
    }

    private sealed record RouteSnapshot(IReadOnlyList<Endpoint> Endpoints, Route[] Routes);

    private sealed record Route(TemplateMatcher Matcher, int SegmentCount, string? Literal)
    {
        public bool Matches(string raw, int end)
        {
            // UsePathBase runs after hosting logs the path. Match the route at the end so the same
            // upload stays masked whether the proxy stripped the prefix or passed it through.
            var start = end;
            for (var i = 0; i < SegmentCount; i++)
            {
                start = raw.AsSpan(0, start).LastIndexOf('/');
                if (start < 0)
                {
                    return false;
                }

                // Most requests share no route with an upload. Reject them before allocating route values.
                if (
                    i == 0
                    && Literal is not null
                    && !raw.AsSpan(0, start).EndsWith(Literal, StringComparison.OrdinalIgnoreCase)
                )
                {
                    return false;
                }
            }

            // A root or parameter-only route would otherwise match every path below an arbitrary prefix.
            if (start > 0 && Literal is null)
            {
                return false;
            }

            var path = new PathString(raw[start..]);
            var values = new RouteValueDictionary();
            return Matcher.TryMatch(path, values) && values.ContainsKey("TusFileId");
        }
    }
}
