// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

/// <summary>
/// Extension members on <see cref="IEndpointConventionBuilder"/> that set the operation id the API document publishes
/// for a Minimal API endpoint.
/// </summary>
[PublicAPI]
public static class OperationIdEndpointConventionBuilderExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>
        /// Publishes <paramref name="operationId"/> as the endpoint's operation id, over its endpoint name and the id
        /// derived from its path. Unlike <c>WithName</c>, it registers no endpoint name, so endpoints in different
        /// documents may share an id. Inside one document the id must be unique, or the document fails when it is
        /// generated. The innermost call wins, so an endpoint's own id beats its route group's; on a route group, the
        /// id reaches every endpoint below it that sets none, so call it on a group only when one endpoint inherits it.
        /// </summary>
        /// <param name="operationId">The operation id, such as <c>Orders_Get</c>. Must not be empty or white space.</param>
        /// <returns>The same endpoint convention builder.</returns>
        /// <exception cref="ArgumentException"><paramref name="operationId"/> is empty or white space.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="operationId"/> is <see langword="null"/>.</exception>
        public TBuilder WithOperationId(string operationId)
        {
            return builder.WithMetadata(new OperationIdAttribute(operationId));
        }
    }
}
