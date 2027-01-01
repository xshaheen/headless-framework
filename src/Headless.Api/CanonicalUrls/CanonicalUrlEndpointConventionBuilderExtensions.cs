// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

/// <summary>
/// Extension members on <see cref="IEndpointConventionBuilder"/> that opt an endpoint, or every endpoint of a route group,
/// out of a part of <see cref="RedirectToCanonicalUrlRule"/>.
/// </summary>
public static class CanonicalUrlEndpointConventionBuilderExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>
        /// Stops the canonical URL rule from appending a trailing slash, for a file-like resource such as
        /// <c>/robots.txt</c>. See <see cref="NoTrailingSlashAttribute"/>.
        /// </summary>
        /// <returns>The same endpoint convention builder.</returns>
        public TBuilder NoTrailingSlash()
        {
            return builder.WithMetadata(new NoTrailingSlashAttribute());
        }

        /// <summary>
        /// Keeps the casing of the query string, for a case-sensitive token such as an OAuth <c>state</c> or a signed
        /// URL. The path is still lowercased. See <see cref="NoLowercaseQueryStringAttribute"/>.
        /// </summary>
        /// <returns>The same endpoint convention builder.</returns>
        public TBuilder NoLowercaseQueryString()
        {
            return builder.WithMetadata(new NoLowercaseQueryStringAttribute());
        }
    }
}
