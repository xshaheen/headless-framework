// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Cloudflare;

/// <summary>
/// Adds <paramref name="tags"/> to the <c>Cache-Tag</c> header of the decorated controller's or action's cacheable
/// responses, so <c>ICloudflareCachePurger</c> can purge them by tag.
/// </summary>
/// <remarks>
/// Applies to MVC controllers and actions; for Minimal API endpoints and route groups, use
/// <c>WithCloudflareCacheTags()</c>. Tags add up: a controller's, an action's, a <c>WithCloudflareCacheTags()</c>
/// convention's, and the request's own <c>AddCloudflareCacheTags()</c> are written together, each once whatever its
/// case. The header goes out only on a response Cloudflare may share (see <c>CdnCacheControlOptions</c>). When the
/// tags pass 16 KB, the response gets <c>Cloudflare-CDN-Cache-Control: no-store</c> and no tags, because Cloudflare
/// would cache it untagged.
/// </remarks>
/// <param name="tags">The tags: printable ASCII with no space or comma.</param>
/// <exception cref="ArgumentException">A tag is empty or holds a control character, whitespace, a comma, or non-ASCII text.</exception>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = true)]
public sealed class CloudflareCacheTagsAttribute(params string[] tags)
    : Attribute,
        ICloudflareCacheTagsMetadata,
        IResourceFilter
{
    /// <summary>The tags the attribute adds.</summary>
    public IReadOnlyList<string> Tags { get; } = CloudflareEdgeCache.ValidateTags(tags);

    void IResourceFilter.OnResourceExecuting(ResourceExecutingContext context) =>
        CloudflareEdgeCache.Register(context.HttpContext);

    void IResourceFilter.OnResourceExecuted(ResourceExecutedContext context) { }
}
