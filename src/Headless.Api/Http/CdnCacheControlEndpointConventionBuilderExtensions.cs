// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

/// <summary>Sets the RFC 9213 <c>CDN-Cache-Control</c> header on an endpoint or every endpoint of a group.</summary>
[PublicAPI]
public static class CdnCacheControlEndpointConventionBuilderExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>
        /// Lets a CDN cache the <c>GET</c> and <c>HEAD</c> 2xx responses of the endpoint or every endpoint of the group,
        /// through the <c>CDN-Cache-Control</c> header. A setting on an inner endpoint or group, or a controller or
        /// action attribute under <c>MapControllers()</c>, wins.
        /// </summary>
        /// <param name="options">The directives to write. See <see cref="CdnCacheControlOptions"/> for when they apply.</param>
        /// <returns>The same endpoint convention builder.</returns>
        public TBuilder WithCdnCacheControl(CdnCacheControlOptions options)
        {
            Argument.IsNotNull(options);

            return _WithCdnMetadata(builder, new CdnCacheControlMetadata(options));
        }

        /// <summary>
        /// Tells CDNs never to store the responses of the endpoint or every endpoint of the group, with
        /// <c>CDN-Cache-Control: no-store</c>, over a cached parent group.
        /// </summary>
        /// <returns>The same endpoint convention builder.</returns>
        public TBuilder WithNoCdnCache()
        {
            return _WithCdnMetadata(builder, new CdnCacheControlMetadata(CdnCacheControlOptions.NoStoreOptions));
        }
    }

    private static TBuilder _WithCdnMetadata<TBuilder>(TBuilder builder, CdnCacheControlMetadata metadata)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(metadata);
        var writer = CdnCacheControl.Writer;
        EdgeCacheDirectives.AddRequestHook(builder, writer.EndpointMarker, writer.Register);

        return builder;
    }
}
