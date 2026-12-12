// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

/// <summary>Endpoint conventions for declaring where an If-Match write gets its entity tag.</summary>
[PublicAPI]
public static class EntityTagSourceEndpointConventionBuilderExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>Names the GET operation that returns the strong entity tag this If-Match write accepts.</summary>
        /// <remarks>
        /// The closest declaration wins, so an endpoint can override its route group's source. The declaration
        /// changes only the OpenAPI document. See <see cref="EntityTagSourceAttribute"/>.
        /// </remarks>
        /// <param name="operationId">The source GET's published operation id.</param>
        /// <returns>The same endpoint convention builder.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="operationId"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="operationId"/> is empty or white space.</exception>
        public TBuilder WithEntityTagSource(string operationId)
        {
            return builder.WithMetadata(new EntityTagSourceAttribute(operationId));
        }
    }
}
