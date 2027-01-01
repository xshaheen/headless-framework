// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

/// <summary>Endpoint conventions for declaring where an If-Match write gets its entity tag.</summary>
public static class EntityTagSourceEndpointConventionBuilderExtensions
{
    /// <summary>Names the GET operation that returns the strong entity tag this If-Match write accepts.</summary>
    /// <remarks>
    /// The closest declaration wins, so an endpoint can override its route group's source. The declaration
    /// changes only the OpenAPI document. See <see cref="EntityTagSourceAttribute"/>.
    /// </remarks>
    /// <typeparam name="TBuilder">The endpoint convention builder type.</typeparam>
    /// <param name="builder">The endpoint convention builder to configure.</param>
    /// <param name="operationId">The source GET's published operation id.</param>
    /// <returns>The same endpoint convention builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="operationId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="operationId"/> is empty or white space.</exception>
    public static TBuilder WithEntityTagSource<TBuilder>(this TBuilder builder, string operationId)
        where TBuilder : IEndpointConventionBuilder
    {
        return builder.WithMetadata(new EntityTagSourceAttribute(operationId));
    }
}
