// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// The checks and lookups the CDN and Cloudflare edge cache headers share: whether a response may be shared, and which
/// endpoint setting applies.
/// </summary>
internal static class EdgeCacheDirectives
{
    public const string NoStore = "no-store";
    public const string Private = "private";

    /// <summary>
    /// Decides whether the response may be shared. Runs inside <c>Response.OnStarting</c>, before the callbacks of the
    /// middleware outside the endpoint, so the <c>Cache-Control</c> it reads is the endpoint's own and not
    /// <c>UseHeadless</c>'s no-cache fallback, which is registered earlier and therefore runs later.
    /// </summary>
    public static EdgeCacheability Evaluate(HttpContext context, bool allowAuthenticated)
    {
        var request = context.Request;
        var response = context.Response;

        if (
            !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            || response.StatusCode is < 200 or > 299
        )
        {
            return EdgeCacheability.NotApplicable;
        }

        if (
            response.Headers.SetCookie.Count > 0
            || (!allowAuthenticated && ClaimsPrincipalAuthentication.IsAuthenticated(context.User))
            || _ForbidsSharing(response.Headers.CacheControl)
        )
        {
            return EdgeCacheability.Personal;
        }

        return EdgeCacheability.Shareable;
    }

    /// <summary>
    /// Writes <paramref name="options"/> to the <paramref name="headerName"/> response header: a restrictive directive
    /// always, the lifetimes only on a shareable response, and <c>no-store</c> on a personal one.
    /// </summary>
    /// <returns>How shareable the response is; <see cref="EdgeCacheability.NotApplicable"/> for restrictive options.</returns>
    public static EdgeCacheability Write(HttpContext context, string headerName, CdnCacheControlOptions options)
    {
        if (options.ToHeaderValue() is not { } value)
        {
            return EdgeCacheability.NotApplicable;
        }

        var headers = context.Response.Headers;

        if (options.IsRestrictive)
        {
            headers[headerName] = value;

            return EdgeCacheability.NotApplicable;
        }

        var cacheability = Evaluate(context, options.AllowAuthenticated);

        switch (cacheability)
        {
            case EdgeCacheability.Shareable:
                headers[headerName] = value;

                break;
            case EdgeCacheability.Personal:
                // Writing nothing would let a CDN rule that caches everything fall back to its own lifetime.
                headers[headerName] = NoStore;

                break;
        }

        return cacheability;
    }

    /// <summary>
    /// Returns the innermost setting of <typeparamref name="T"/> for the request's endpoint: an MVC action's attribute
    /// before its controller's, either before a <c>MapControllers()</c> convention, and a Minimal API endpoint's
    /// convention before its route group's.
    /// </summary>
    public static T? ResolveInnermost<T>(HttpContext context)
        where T : class
    {
        if (context.GetEndpoint()?.Metadata is not { } metadata)
        {
            return null;
        }

        // MVC lists controller and action attributes before the MapControllers() conventions, so the plain last-wins
        // lookup would let the outermost convention beat an action's own attribute.
        if (metadata.GetMetadata<ActionDescriptor>()?.EndpointMetadata is { } attributes)
        {
            for (var i = attributes.Count - 1; i >= 0; i--)
            {
                if (attributes[i] is T attribute)
                {
                    return attribute;
                }
            }
        }

        var ordered = metadata.GetOrderedMetadata<T>();

        return ordered.Count > 0 ? ordered[^1] : null;
    }

    /// <summary>
    /// Runs <paramref name="hook"/> before the endpoint of every route the convention reaches, once per endpoint
    /// however many groups and endpoints apply it.
    /// </summary>
    public static void AddRequestHook(IEndpointConventionBuilder builder, object marker, Action<HttpContext> hook)
    {
        // The request delegate exists only once the endpoint is built, so the wrap is a final convention.
        builder.Finally(endpoint =>
        {
            // A group and its endpoint can both apply the convention; the hook is idempotent, but one wrap is enough.
            if (endpoint.Metadata.Contains(marker) || endpoint.RequestDelegate is not { } next)
            {
                return;
            }

            endpoint.Metadata.Add(marker);
            endpoint.RequestDelegate = context =>
            {
                hook(context);

                return next(context);
            };
        });
    }

    /// <summary>Whether <paramref name="headerValue"/> already carries a non-shareable cache directive.</summary>
    public static bool IsRestrictiveHeaderValue(StringValues headerValue) => _ForbidsSharing(headerValue);

    private static bool _ForbidsSharing(StringValues cacheControl)
    {
        foreach (var value in cacheControl)
        {
            if (value is null)
            {
                continue;
            }

            foreach (var range in value.AsSpan().Split(','))
            {
                var directive = value.AsSpan()[range].Trim();
                var equals = directive.IndexOf('=');
                var name = (equals < 0 ? directive : directive[..equals]).TrimEnd();

                if (
                    name.Equals(NoStore, StringComparison.OrdinalIgnoreCase)
                    || name.Equals(Private, StringComparison.OrdinalIgnoreCase)
                )
                {
                    return true;
                }
            }
        }

        return false;
    }
}

/// <summary>Whether a response may be stored by a cache shared between users, such as a CDN.</summary>
internal enum EdgeCacheability
{
    /// <summary>Not a <c>GET</c> or <c>HEAD</c> 2xx response; the edge headers stay off it.</summary>
    NotApplicable = 0,

    /// <summary>A <c>GET</c> or <c>HEAD</c> 2xx response that belongs to one user or that the endpoint opted out of sharing.</summary>
    Personal = 1,

    /// <summary>A <c>GET</c> or <c>HEAD</c> 2xx response every caller may share.</summary>
    Shareable = 2,
}
