// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Checks;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Cloudflare;

/// <summary>
/// Lets Cloudflare cache the decorated controller's or action's <c>GET</c> and <c>HEAD</c> 2xx responses for
/// <paramref name="maxAgeSeconds"/>, through the <c>Cloudflare-CDN-Cache-Control</c> header, which only Cloudflare
/// reads.
/// </summary>
/// <remarks>
/// Applies to MVC controllers and actions; for Minimal API endpoints and route groups, use
/// <c>WithCloudflareCacheControl()</c> or <c>WithNoCloudflareCache()</c>. An action's attribute wins over its
/// controller's, and either wins over a <c>WithCloudflareCacheControl()</c> or <c>WithNoCloudflareCache()</c>
/// convention on <c>MapControllers()</c>. A call to <c>SetCloudflareCacheControl()</c> or
/// <c>SetNoCloudflareCache()</c> during the request wins over all of them. The header follows the same rules as
/// <see cref="CdnCacheControlOptions"/>.
/// </remarks>
/// <param name="maxAgeSeconds">How long Cloudflare may serve the response, in seconds.</param>
/// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAgeSeconds"/> is negative.</exception>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class CloudflareCacheControlAttribute(int maxAgeSeconds)
    : Attribute,
        ICloudflareCacheControlMetadata,
        IResourceFilter
{
    /// <summary>How long Cloudflare may serve the response, in seconds.</summary>
    public int MaxAgeSeconds { get; } = Argument.IsPositiveOrZero(maxAgeSeconds);

    /// <summary>
    /// How long, in seconds, Cloudflare may serve the stale response while it fetches a fresh one. Zero, the default,
    /// leaves the directive out.
    /// </summary>
    public int StaleWhileRevalidateSeconds
    {
        get;
        set => field = Argument.IsPositiveOrZero(value);
    }

    /// <summary>
    /// How long, in seconds, Cloudflare may serve the stale response when the origin fails. Zero, the default, leaves
    /// the directive out.
    /// </summary>
    public int StaleIfErrorSeconds
    {
        get;
        set => field = Argument.IsPositiveOrZero(value);
    }

    /// <summary>Whether Cloudflare must revalidate the response once it is stale.</summary>
    public bool MustRevalidate { get; set; }

    /// <summary>Whether responses to authenticated requests may be cached too. Default is <see langword="false"/>.</summary>
    public bool AllowAuthenticated { get; set; }

    CdnCacheControlOptions ICloudflareCacheControlMetadata.Options =>
        CdnCacheControlOptions.FromSeconds(
            MaxAgeSeconds,
            StaleWhileRevalidateSeconds,
            StaleIfErrorSeconds,
            MustRevalidate,
            AllowAuthenticated
        );

    void IResourceFilter.OnResourceExecuting(ResourceExecutingContext context) =>
        CloudflareEdgeCache.Register(context.HttpContext);

    void IResourceFilter.OnResourceExecuted(ResourceExecutedContext context) { }
}

/// <summary>
/// Tells Cloudflare never to store the decorated MVC controller's or action's responses, with
/// <c>Cloudflare-CDN-Cache-Control: no-store</c>, over a cached controller or a <c>WithCloudflareCacheControl()</c>
/// convention on <c>MapControllers()</c>. For Minimal API endpoints and route groups, use
/// <c>WithNoCloudflareCache()</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
public sealed class NoCloudflareCacheAttribute
    : Attribute,
        ICloudflareCacheControlMetadata,
        IAuthorizationFilter,
        IOrderedFilter,
        IResourceFilter
{
    CdnCacheControlOptions ICloudflareCacheControlMetadata.Options => CdnCacheControlOptions.NoStoreOptions;

    // Run ahead of other MVC authorization filters so a short-circuited authorization response still gets no-store.
    int IOrderedFilter.Order => int.MinValue;

    void IAuthorizationFilter.OnAuthorization(AuthorizationFilterContext context) =>
        CloudflareEdgeCache.Register(context.HttpContext);

    void IResourceFilter.OnResourceExecuting(ResourceExecutingContext context) =>
        CloudflareEdgeCache.Register(context.HttpContext);

    void IResourceFilter.OnResourceExecuted(ResourceExecutedContext context) { }
}
