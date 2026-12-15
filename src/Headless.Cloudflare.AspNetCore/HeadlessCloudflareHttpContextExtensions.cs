// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Checks;
using Headless.Cloudflare;

namespace Microsoft.AspNetCore.Http;

/// <summary>Reads what Cloudflare said about a request, and sets the Cloudflare cache headers of its response.</summary>
[PublicAPI]
public static class HeadlessCloudflareHttpContextExtensions
{
    /// <summary>Returns what Cloudflare said about the request.</summary>
    /// <param name="context">The current HTTP context.</param>
    /// <returns>
    /// The request's Cloudflare data, or <see langword="null"/> when <c>UseCloudflareProxy()</c> is not in the pipeline
    /// ahead of the caller. Check <see cref="ICloudflareRequestFeature.IsFromCloudflare"/> before trusting a value.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public static ICloudflareRequestFeature? GetCloudflareRequest(this HttpContext context)
    {
        Argument.IsNotNull(context);

        return context.Features.Get<ICloudflareRequestFeature>();
    }

    /// <summary>
    /// Sets the <c>Cloudflare-CDN-Cache-Control</c> header the response gets when it starts, over any endpoint
    /// convention or attribute. See <see cref="CdnCacheControlOptions"/> for when the directives apply.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="options">The directives to write.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The response has already started.</exception>
    public static void SetCloudflareCacheControl(this HttpContext context, CdnCacheControlOptions options)
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(options);

        CloudflareEdgeCache.SetOptions(context, options);
    }

    /// <summary>
    /// Tells Cloudflare never to store this response, with <c>Cloudflare-CDN-Cache-Control: no-store</c>, over any
    /// endpoint convention or attribute.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The response has already started.</exception>
    public static void SetNoCloudflareCache(this HttpContext context)
    {
        Argument.IsNotNull(context);

        CloudflareEdgeCache.SetOptions(context, CdnCacheControlOptions.NoStoreOptions);
    }

    /// <summary>
    /// Adds <paramref name="tags"/> to the <c>Cache-Tag</c> header of this response, on top of the endpoint's own tags,
    /// so <c>ICloudflareCachePurger</c> can purge it by tag. The header goes out only on a response Cloudflare may share.
    /// </summary>
    /// <param name="context">The HTTP context.</param>
    /// <param name="tags">The tags: printable ASCII with no space or comma.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> or <paramref name="tags"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// A tag is empty or holds a control character, whitespace, a comma, or non-ASCII text, or the request's tags would
    /// pass Cloudflare's 16 KB <c>Cache-Tag</c> limit.
    /// </exception>
    /// <exception cref="InvalidOperationException">The response has already started.</exception>
    public static void AddCloudflareCacheTags(this HttpContext context, params IEnumerable<string> tags)
    {
        Argument.IsNotNull(context);
        Argument.IsNotNull(tags);

        CloudflareEdgeCache.AddTags(context, tags);
    }
}
