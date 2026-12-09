// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Decides whether a request comes from the request's own origin, and reads web origins (a scheme, a host, and an
/// optional port) the way browsers serialize them in the <c>Origin</c> header.
/// </summary>
/// <remarks>
/// The <c>RequireSameOrigin()</c> endpoint convention, the <c>[RequireSameOrigin]</c> MVC attribute, and the
/// dashboard's live stream all decide through <see cref="IsAllowed"/>, and the CORS options read their configured
/// origins through <see cref="TryParseOrigin"/>.
/// </remarks>
[PublicAPI]
public static class SameOriginRequest
{
    private const string _SecFetchSite = "Sec-Fetch-Site";

    /// <summary>
    /// Returns whether <paramref name="request"/> may proceed under a same-origin requirement.
    /// </summary>
    /// <param name="request">The request to check.</param>
    /// <param name="missingOriginPolicy">
    /// How to answer a request that carries neither <c>Origin</c> nor <c>Sec-Fetch-Site</c>.
    /// </param>
    /// <returns>
    /// <see langword="false"/> on any method when <c>Origin</c> names an origin other than the request's own scheme,
    /// host, and port, or is not a single serialized origin, or when <c>Sec-Fetch-Site</c> is <c>same-site</c> or
    /// <c>cross-site</c>. The opaque <c>Origin: null</c> passes only when the browser also marks the request
    /// <c>Sec-Fetch-Site: same-origin</c>. A request with neither header is answered by
    /// <paramref name="missingOriginPolicy"/>. Otherwise <see langword="true"/>.
    /// </returns>
    /// <remarks>
    /// A page served with <c>Referrer-Policy: no-referrer</c> sends <c>Origin: null</c> on its own form posts. The
    /// browser sets <c>Sec-Fetch-Site</c> and a page cannot forge it, so <c>same-origin</c> there places the request;
    /// a sandboxed frame or a <c>file:</c> page sends <c>Origin: null</c> with <c>cross-site</c>, or with no
    /// <c>Sec-Fetch-Site</c> at all, and stays refused.
    /// The match is exact: a sibling subdomain is refused even though it is same-site and a CORS policy's
    /// <c>AllowedOriginTemplates</c> admits it, because a page on a sibling subdomain still receives the site's
    /// <c>SameSite</c> cookies. Behind a reverse proxy, apply its forwarded headers before the check
    /// (<c>UseForwardedHeaders</c> with <c>X-Forwarded-Proto</c> and <c>X-Forwarded-Host</c>), or the request's own
    /// origin is the proxy's view of it and every browser request is refused.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    public static bool IsAllowed(
        HttpRequest request,
        MissingOriginPolicy missingOriginPolicy = MissingOriginPolicy.AllowSafeMethods
    )
    {
        Argument.IsNotNull(request);

        var origins = request.Headers.Origin;
        var fetchSites = request.Headers[_SecFetchSite];

        if (origins.Count == 0 && fetchSites.Count == 0)
        {
            return missingOriginPolicy == MissingOriginPolicy.Allow || _IsSafeMethod(request.Method);
        }

        if (origins.Count != 0 && !_IsOwnOrigin(request, origins) && !_IsOpaqueOriginOfOwnPage(origins, fetchSites))
        {
            return false;
        }

        foreach (var site in fetchSites)
        {
            var value = site.AsSpan().Trim();

            if (
                value.Equals("same-site", StringComparison.OrdinalIgnoreCase)
                || value.Equals("cross-site", StringComparison.OrdinalIgnoreCase)
            )
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Parses <paramref name="value"/> as a serialized origin: an absolute URI with a scheme and host, an optional
    /// non-default port, and no user info, path, trailing slash, query, or fragment.
    /// </summary>
    /// <param name="value">The text to parse, such as <c>https://app.example.com</c> or <c>capacitor://localhost</c>.</param>
    /// <param name="origin">The parsed origin, or <see langword="null"/> when <paramref name="value"/> is not one.</param>
    /// <param name="problem">
    /// Why <paramref name="value"/> is not a serialized origin, as a sentence that completes "Origin 'value' ...", or
    /// <see langword="null"/> when it is one.
    /// </param>
    /// <returns><see langword="true"/> when <paramref name="value"/> is a serialized origin.</returns>
    /// <remarks>
    /// The rules match what a browser writes in <c>Origin</c>, so a configured origin that breaks one would silently
    /// match nothing: the browser drops a default port, never sends a path, and sends a <c>file:</c> page's origin as
    /// <c>Origin: null</c>. Any scheme with a host is accepted, because hybrid mobile webviews send origins such
    /// as <c>capacitor://localhost</c>.
    /// </remarks>
    public static bool TryParseOrigin(
        string? value,
        [NotNullWhen(true)] out Uri? origin,
        [NotNullWhen(false)] out string? problem
    )
    {
        origin = _ParseOrigin(value, out var reason);

        if (origin is not null)
        {
            problem = null;
            return true;
        }

        problem = reason ?? "is not a serialized origin.";
        return false;
    }

    // Returns the origin, or null with the reason it is not one.
    private static Uri? _ParseOrigin(string? value, out string? problem)
    {
        problem = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            problem = "must not be empty.";
            return null;
        }

        // Uri silently trims surrounding whitespace, which would hide a copy-paste error in configuration.
        if (value.AsSpan().Trim().Length != value.Length)
        {
            problem = "must not contain leading or trailing whitespace.";
            return null;
        }

        // A file URL serializes to the opaque origin 'null', so it can never match.
        if (
            !value.Contains("://", StringComparison.Ordinal)
            || !Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || string.IsNullOrEmpty(uri.Host)
            || string.Equals(uri.Scheme, Uri.UriSchemeFile, StringComparison.Ordinal)
        )
        {
            problem = "must be an absolute origin with a scheme and host, such as 'https://app.example.com'.";
            return null;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            problem = "must not contain user info.";
            return null;
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            problem = "must not contain a query or fragment.";
            return null;
        }

        // Uri normalizes an empty path to '/', so read the raw string: 'https://a.com/' and 'https://a.com/x' both
        // fail, since the browser's Origin header never carries a path.
        var authorityStart = value.IndexOf("://", StringComparison.Ordinal) + 3;

        if (value.IndexOf('/', authorityStart) >= 0)
        {
            problem = "must not contain a path or trailing slash.";
            return null;
        }

        // Browsers drop a default port from the Origin header, and ASP.NET compares configured origins as lowercased
        // strings without dropping it, so 'https://a.com:443' would never match. The bracket check keeps an IPv6
        // literal's colons from reading as a port.
        var authority = value.AsSpan(authorityStart);

        if (uri.IsDefaultPort && authority.LastIndexOf(':') > authority.LastIndexOf(']'))
        {
            problem = $"must not spell out the default port; write it as '{uri.Scheme}://{uri.Authority}'.";
            return null;
        }

        return uri;
    }

    private static bool _IsOwnOrigin(HttpRequest request, StringValues origins)
    {
        if (origins.Count != 1 || !request.Host.HasValue || !TryParseOrigin(origins[0], out var origin, out _))
        {
            return false;
        }

        var requestPort =
            request.Host.Port
            ?? (string.Equals(request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80);

        return string.Equals(origin.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(origin.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
            && origin.Port == requestPort;
    }

    // 'Origin: null' alone says nothing about where the request came from; the browser's own same-origin marker does.
    private static bool _IsOpaqueOriginOfOwnPage(StringValues origins, StringValues fetchSites)
    {
        if (origins.Count != 1 || !string.Equals(origins[0], "null", StringComparison.Ordinal) || fetchSites.Count == 0)
        {
            return false;
        }

        foreach (var site in fetchSites)
        {
            if (!site.AsSpan().Trim().Equals("same-origin", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool _IsSafeMethod(string method)
    {
        return HttpMethods.IsGet(method)
            || HttpMethods.IsHead(method)
            || HttpMethods.IsOptions(method)
            || HttpMethods.IsTrace(method);
    }
}
