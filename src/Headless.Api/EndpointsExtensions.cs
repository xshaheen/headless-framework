// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Extension methods on <see cref="WebApplication"/> for mapping host-based permanent redirect routes.
/// </summary>
public static class EndpointsExtensions
{
    /// <summary>
    /// Maps a catch-all <c>GET /{*path}</c> route constrained to <paramref name="redirectHosts"/>
    /// that issues a 301 permanent redirect to the corresponding path under <paramref name="mainHost"/>.
    /// No route is registered when <paramref name="redirectHosts"/> is <see langword="null"/> or empty.
    /// The route allows anonymous requests, so a fallback authorization policy does not turn the redirect into 401,
    /// and it is excluded from API descriptions.
    /// </summary>
    /// <param name="app">The web application to map the route on.</param>
    /// <param name="mainHost">
    /// The canonical host URL (scheme + host + optional port, e.g. <c>https://example.com</c>).
    /// Must be an absolute URI.
    /// </param>
    /// <param name="redirectHosts">
    /// Additional host names that should redirect to <paramref name="mainHost"/>, such as <c>www.example.com</c> or
    /// <c>example.net:8080</c>. Host names, not URLs: each entry is passed to
    /// <see cref="Microsoft.AspNetCore.Builder.RoutingEndpointConventionBuilderExtensions.RequireHost"/>, so an entry
    /// with a scheme never matches.
    /// </param>
    /// <exception cref="UriFormatException"><paramref name="mainHost"/> is not a well-formed absolute URI.</exception>
    public static void MapHostRedirects(this WebApplication app, string mainHost, string[]? redirectHosts)
    {
        if (redirectHosts is not { Length: > 0 })
        {
            return;
        }

        var mainHostBaseUri = new Uri(mainHost, UriKind.Absolute);

        app.MapGet(
#pragma warning disable ASP0018 // The handler reads the full path and query from HttpContext; the catch-all only matches every path.
                pattern: "{*path}",
#pragma warning restore ASP0018
                handler: (HttpContext context) =>
                    BuildRedirectResultOrBadRequest(
                        context.Request.PathBase,
                        context.Request.Path,
                        context.Request.QueryString,
                        mainHostBaseUri,
                        context.RequestServices
                    )
            )
            .RequireHost(redirectHosts)
            .AllowAnonymous()
            .ExcludeFromDescription();
    }

    /// <summary>
    /// Builds a permanent redirect to <paramref name="mainHostBaseUri"/> preserving the original
    /// path base, path, and query, or returns a normalized 400 <c>ProblemDetails</c> when the resulting URI
    /// does not match <paramref name="mainHostBaseUri"/> on scheme + host + port. The mismatch
    /// branch guards against open-redirect attempts that smuggle a different host in the path.
    /// </summary>
    internal static IResult BuildRedirectResultOrBadRequest(
        PathString requestPathBase,
        PathString requestPath,
        QueryString queryString,
        Uri mainHostBaseUri,
        IServiceProvider requestServices
    )
    {
        var redirectUri = BuildRedirectUri(mainHostBaseUri, requestPathBase, requestPath, queryString);
        return _IsHostMatch(redirectUri, mainHostBaseUri)
            ? Results.Redirect(redirectUri.AbsoluteUri, permanent: true)
            : _BadRequest(requestServices);
    }

    /// <summary>
    /// Pure helper: returns a permanent redirect when <paramref name="redirectUri"/> matches
    /// <paramref name="mainHostBaseUri"/> on scheme + host + port, otherwise returns a 400
    /// <c>ProblemDetails</c> built by <paramref name="problemDetailsCreator"/>. Kept separate so
    /// the mismatch branch is reachable from unit tests without depending on
    /// <see cref="BuildRedirectUri(Uri, PathString, QueryString)"/> producing a structurally-different host.
    /// </summary>
    internal static IResult BuildRedirectResultOrBadRequest(
        Uri redirectUri,
        Uri mainHostBaseUri,
        IProblemDetailsCreator problemDetailsCreator
    )
    {
        // Defense-in-depth: this branch is unreachable in production because BuildRedirectUri
        // constructs the absolute URI from mainHostBaseUri.Scheme/Host/Port directly. Keep the
        // check so consumers who modify BuildRedirectUri to allow alternate hosts still get the
        // open-redirect guard. Do not remove without auditing all BuildRedirectUri call sites.
        if (!_IsHostMatch(redirectUri, mainHostBaseUri))
        {
            return Results.Problem(problemDetailsCreator.BadRequest());
        }

        return Results.Redirect(redirectUri.AbsoluteUri, permanent: true);
    }

    internal static Uri BuildRedirectUri(Uri mainHostBaseUri, PathString requestPath, QueryString requestQuery) =>
        BuildRedirectUri(mainHostBaseUri, PathString.Empty, requestPath, requestQuery);

    internal static Uri BuildRedirectUri(
        Uri mainHostBaseUri,
        PathString requestPathBase,
        PathString requestPath,
        QueryString requestQuery
    )
    {
        var host = mainHostBaseUri.IsDefaultPort
            ? new HostString(mainHostBaseUri.Host)
            : new HostString(mainHostBaseUri.Host, mainHostBaseUri.Port);

        return new Uri(
            UriHelper.BuildAbsolute(
                mainHostBaseUri.Scheme,
                host,
                pathBase: requestPathBase,
                path: requestPath,
                query: requestQuery
            ),
            UriKind.Absolute
        );
    }

    private static IResult _BadRequest(IServiceProvider requestServices)
    {
        return requestServices.GetService<IProblemDetailsCreator>() is { } creator
            ? Results.Problem(creator.BadRequest())
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest);
    }

    private static bool _IsHostMatch(Uri redirectUri, Uri mainHostBaseUri)
    {
        return string.Equals(redirectUri.Host, mainHostBaseUri.Host, StringComparison.Ordinal)
            && string.Equals(redirectUri.Scheme, mainHostBaseUri.Scheme, StringComparison.Ordinal)
            && redirectUri.Port == mainHostBaseUri.Port;
    }
}
