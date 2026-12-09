// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Checks;
using Microsoft.AspNetCore.Builder;

namespace Headless.Cloudflare;

/// <summary>
/// Sets the <c>Cloudflare-CDN-Cache-Control</c> and <c>Cache-Tag</c> headers on an endpoint or every endpoint of a
/// group.
/// </summary>
[PublicAPI]
public static class CloudflareEdgeCacheEndpointConventionBuilderExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>
        /// Lets Cloudflare cache the <c>GET</c> and <c>HEAD</c> 2xx responses of the endpoint or every endpoint of the
        /// group, through <c>Cloudflare-CDN-Cache-Control</c>. A setting on an inner endpoint or group, or a controller
        /// or action attribute under <c>MapControllers()</c>, wins.
        /// </summary>
        /// <param name="options">The directives to write. See <see cref="CdnCacheControlOptions"/> for when they apply.</param>
        /// <returns>The same endpoint convention builder.</returns>
        public TBuilder WithCloudflareCacheControl(CdnCacheControlOptions options)
        {
            Argument.IsNotNull(options);

            return _WithEdgeCacheMetadata(builder, new CloudflareCacheControlMetadata(options));
        }

        /// <summary>
        /// Tells Cloudflare never to store the responses of the endpoint or every endpoint of the group, with
        /// <c>Cloudflare-CDN-Cache-Control: no-store</c>, over a cached parent group.
        /// </summary>
        /// <returns>The same endpoint convention builder.</returns>
        public TBuilder WithNoCloudflareCache()
        {
            return _WithEdgeCacheMetadata(
                builder,
                new CloudflareCacheControlMetadata(CdnCacheControlOptions.NoStoreOptions)
            );
        }

        /// <summary>
        /// Adds <paramref name="tags"/> to the <c>Cache-Tag</c> header of the cacheable responses of the endpoint or
        /// every endpoint of the group. Tags add up across groups, endpoints, attributes, and the request's own
        /// <c>AddCloudflareCacheTags()</c>.
        /// </summary>
        /// <param name="tags">The tags: printable ASCII with no space or comma.</param>
        /// <returns>The same endpoint convention builder.</returns>
        /// <exception cref="ArgumentException">A tag is empty or holds a control character, whitespace, a comma, or non-ASCII text.</exception>
        public TBuilder WithCloudflareCacheTags(params string[] tags)
        {
            return _WithEdgeCacheMetadata(
                builder,
                new CloudflareCacheTagsMetadata(CloudflareEdgeCache.ValidateTags(tags))
            );
        }
    }

    private static TBuilder _WithEdgeCacheMetadata<TBuilder>(TBuilder builder, object metadata)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(metadata);
        EdgeCacheDirectives.AddRequestHook(builder, CloudflareEdgeCache.EndpointMarker, CloudflareEdgeCache.Register);

        return builder;
    }
}
