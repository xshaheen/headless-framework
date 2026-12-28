// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Authentication.AspNetCore.Internal;
using Headless.Checks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Headless.Authentication.AspNetCore;

/// <summary>
/// Shared fail-closed same-origin evaluator used by <see cref="RequireSameOriginAttribute"/> (MVC) and
/// <c>RequireSameOrigin()</c> (Minimal API) so cookie-bearing endpoints enforce identical CSRF rules everywhere.
/// </summary>
public static class SameOriginRequestValidator
{
    /// <summary>The browser fetch-metadata header name (<c>Sec-Fetch-Site</c>).</summary>
    public const string SecFetchSiteHeaderName = "Sec-Fetch-Site";

    /// <summary>
    /// Returns an HTTP 403 <see cref="ProblemDetails"/> carrying <see cref="SameOriginOptions.RejectionError"/> when
    /// <paramref name="context"/> fails the same-origin check, or <see langword="null"/> when the request passes.
    /// </summary>
    public static ProblemDetails? Validate(HttpContext context)
    {
        Argument.IsNotNull(context);

        if (IsSameOrigin(context))
        {
            return null;
        }

        var options = context.RequestServices.GetService<IOptionsMonitor<SameOriginOptions>>()?.CurrentValue
            ?? context.RequestServices.GetService<IOptions<SameOriginOptions>>()?.Value
            ?? new SameOriginOptions();

        var error = options.RejectionError();
        var creator = context.RequestServices.GetService<IProblemDetailsCreator>();

        if (creator is not null)
        {
            return creator.Forbidden(error: error);
        }

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Type = HeadlessProblemDetailsConstants.Types.Forbidden,
            Title = HeadlessProblemDetailsConstants.Titles.Forbidden,
            Detail = error.Message,
            Instance = context.Request.Path.Value,
        };
        problem.Extensions["error"] = ProblemDetailsError.From(error);
        return problem;
    }

    /// <summary>Returns whether <paramref name="context"/> passes the configured <see cref="SameOriginOptions"/>.</summary>
    public static bool IsSameOrigin(HttpContext context)
    {
        Argument.IsNotNull(context);

        var options = context.RequestServices.GetService<IOptionsMonitor<SameOriginOptions>>()?.CurrentValue
            ?? context.RequestServices.GetService<IOptions<SameOriginOptions>>()?.Value
            ?? new SameOriginOptions();

        return IsSameOrigin(context.Request, options);
    }

    /// <summary>
    /// Evaluates <paramref name="request"/> against <paramref name="options"/> and fails closed on missing, repeated,
    /// unknown, or contradictory <c>Origin</c> and <c>Sec-Fetch-Site</c> headers.
    /// </summary>
    public static bool IsSameOrigin(HttpRequest request, SameOriginOptions options)
    {
        Argument.IsNotNull(request);
        Argument.IsNotNull(options);

        var headers = request.Headers;
        var origin = headers[HeaderNames.Origin];
        var fetchSite = headers[SecFetchSiteHeaderName];
        var hasOrigin = !StringValues.IsNullOrEmpty(origin);
        var hasFetchSite = !StringValues.IsNullOrEmpty(fetchSite);

        if (!hasOrigin && !hasFetchSite)
        {
            return false;
        }

        var isSelf = false;
        var originIsAllowed = false;

        if (hasOrigin)
        {
            if (origin.Count != 1)
            {
                return false;
            }

            var value = origin[0]!;

            // Reject opaque ("null") and malformed origins before evaluating allowlists or custom predicates.
            if (!_IsValidHttpOrigin(value))
            {
                return false;
            }

            isSelf = string.Equals(value, _RequestOrigin(request), StringComparison.OrdinalIgnoreCase);
            originIsAllowed =
                !isSelf
                && (_IsAllowed(value, options.AllowedOrigins) || options.IsOriginAllowed?.Invoke(value) == true);

            if (!isSelf && !originIsAllowed)
            {
                return false;
            }
        }

        if (hasFetchSite)
        {
            if (fetchSite.Count != 1)
            {
                return false;
            }

            var site = fetchSite[0];

            // 'same-origin' must never contradict a non-self Origin header; 'same-site' covers sibling subdomains the
            // API may not trust, so it passes only with an explicitly allowed Origin. 'cross-site', 'none', and unknown
            // values always fail closed.
            var siteAllowed =
                (string.Equals(site, "same-origin", StringComparison.Ordinal) && (!hasOrigin || isSelf))
                || (string.Equals(site, "same-site", StringComparison.Ordinal) && originIsAllowed);

            if (!siteAllowed)
            {
                return false;
            }
        }

        return options.RequiredHeaderName is not { } requiredHeader || _HasNonWhitespaceValue(headers, requiredHeader);
    }

    private static bool _HasNonWhitespaceValue(IHeaderDictionary headers, string headerName)
    {
        if (!headers.TryGetValue(headerName, out var values))
        {
            return false;
        }

        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return true;
            }
        }

        return false;
    }

    private static bool _IsValidHttpOrigin(string origin)
    {
        return HttpSyntax.DescribeOriginProblem(origin) is null
            && (
                origin.StartsWith(Uri.UriSchemeHttps + "://", StringComparison.OrdinalIgnoreCase)
                || origin.StartsWith(Uri.UriSchemeHttp + "://", StringComparison.OrdinalIgnoreCase)
            );
    }

    private static string _RequestOrigin(HttpRequest request)
    {
        var host = request.Host;
        var defaultPort = string.Equals(request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? 443
            : 80;
        var authority = host.Port == defaultPort ? new HostString(host.Host).ToUriComponent() : host.ToUriComponent();

        return request.Scheme + "://" + authority;
    }

    private static bool _IsAllowed(string origin, List<string> allowedOrigins)
    {
        foreach (var allowed in allowedOrigins)
        {
            if (string.Equals(origin, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
