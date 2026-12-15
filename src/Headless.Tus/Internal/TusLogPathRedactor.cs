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
    // The logger factory is built before mapping. Read the final patterns (including route groups) on first use,
    // since hosting logs the first request before routing populates its route values.
    private readonly Lazy<Route[]> _routes = new(() => _GetRoutes(services));

    public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
    {
        redacted = null;
        if (path.Length < 2 || path[0] != '/')
        {
            return false;
        }

        var end = path.AsSpan().TrimEnd('/');
        foreach (var route in _routes.Value)
        {
            if (route.Matches(path, end.Length))
            {
                redacted = $"{end[..(end.LastIndexOf('/') + 1)]}***";
                return true;
            }
        }

        return false;
    }

    private static Route[] _GetRoutes(IServiceProvider services)
    {
        var routes = new List<Route>();
        if (services.GetService<EndpointDataSource>() is { } source)
        {
            foreach (var route in source.Endpoints.OfType<RouteEndpoint>())
            {
                if (route.Metadata.GetMetadata<TusEndpointRegistration>() is null)
                {
                    continue;
                }

                var matcher = new TemplateMatcher(new RouteTemplate(route.RoutePattern), []);
                var segments = route.RoutePattern.PathSegments;
                var literal =
                    segments.Count > 1 && segments[^2].Parts is [RoutePatternLiteralPart part]
                        ? "/" + part.Content
                        : null;
                routes.Add(new Route(matcher, segments.Count, literal));
            }
        }

        return [.. routes];
    }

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
