// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Api;

/// <summary>
/// Lets a CDN cache the decorated controller's or action's <c>GET</c> and <c>HEAD</c> 2xx responses for
/// <paramref name="maxAgeSeconds"/>, through the RFC 9213 <c>CDN-Cache-Control</c> header.
/// </summary>
/// <remarks>
/// Applies to MVC controllers and actions; for Minimal API endpoints and route groups, use
/// <c>WithCdnCacheControl()</c> or <c>WithNoCdnCache()</c>. An action's attribute wins over its controller's, and
/// either wins over a <c>WithCdnCacheControl()</c> or <c>WithNoCdnCache()</c> convention on <c>MapControllers()</c>.
/// A call to <c>SetCdnCacheControl()</c> or <c>SetNoCdnCache()</c> during the request wins over all of them. See
/// <see cref="CdnCacheControlOptions"/> for when the header is written.
/// </remarks>
/// <param name="maxAgeSeconds">How long the CDN may serve the response, in seconds.</param>
/// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAgeSeconds"/> is negative.</exception>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class CdnCacheControlAttribute(int maxAgeSeconds) : Attribute, ICdnCacheControlMetadata, IResourceFilter
{
    /// <summary>How long the CDN may serve the response, in seconds.</summary>
    public int MaxAgeSeconds { get; } = Argument.IsPositiveOrZero(maxAgeSeconds);

    /// <summary>
    /// How long, in seconds, the CDN may serve the stale response while it fetches a fresh one. Zero, the default, leaves
    /// the directive out.
    /// </summary>
    public int StaleWhileRevalidateSeconds
    {
        get;
        set => field = Argument.IsPositiveOrZero(value);
    }

    /// <summary>
    /// How long, in seconds, the CDN may serve the stale response when the origin fails. Zero, the default, leaves the
    /// directive out.
    /// </summary>
    public int StaleIfErrorSeconds
    {
        get;
        set => field = Argument.IsPositiveOrZero(value);
    }

    /// <summary>Whether the CDN must revalidate the response once it is stale.</summary>
    public bool MustRevalidate { get; set; }

    /// <summary>Whether responses to authenticated requests may be cached too. Default is <see langword="false"/>.</summary>
    public bool AllowAuthenticated { get; set; }

    CdnCacheControlOptions ICdnCacheControlMetadata.Options =>
        CdnCacheControlOptions.FromSeconds(
            MaxAgeSeconds,
            StaleWhileRevalidateSeconds,
            StaleIfErrorSeconds,
            MustRevalidate,
            AllowAuthenticated
        );

    void IResourceFilter.OnResourceExecuting(ResourceExecutingContext context) =>
        CdnCacheControl.Writer.Register(context.HttpContext);

    void IResourceFilter.OnResourceExecuted(ResourceExecutedContext context) { }
}

/// <summary>
/// Tells CDNs never to store the decorated MVC controller's or action's responses, with
/// <c>CDN-Cache-Control: no-store</c>, over a cached controller or a <c>WithCdnCacheControl()</c> convention on
/// <c>MapControllers()</c>. For Minimal API endpoints and route groups, use <c>WithNoCdnCache()</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class NoCdnCacheAttribute
    : Attribute,
        ICdnCacheControlMetadata,
        IAuthorizationFilter,
        IOrderedFilter,
        IResourceFilter
{
    CdnCacheControlOptions ICdnCacheControlMetadata.Options => CdnCacheControlOptions.NoStoreOptions;

    // Run ahead of other MVC authorization filters so a short-circuited authorization response still gets no-store.
    int IOrderedFilter.Order => int.MinValue;

    void IAuthorizationFilter.OnAuthorization(AuthorizationFilterContext context) =>
        CdnCacheControl.Writer.Register(context.HttpContext);

    void IResourceFilter.OnResourceExecuting(ResourceExecutingContext context) =>
        CdnCacheControl.Writer.Register(context.HttpContext);

    void IResourceFilter.OnResourceExecuted(ResourceExecutedContext context) { }
}
