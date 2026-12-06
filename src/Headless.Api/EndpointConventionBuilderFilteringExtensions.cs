// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

/// <summary>
/// Extension members on <see cref="IEndpointConventionBuilder" /> for forwarding endpoint conventions to only a subset
/// of endpoints, such as MVC controller actions carrying a marker attribute or metadata item.
/// </summary>
[PublicAPI]
public static class EndpointConventionBuilderFilteringExtensions
{
    extension(IEndpointConventionBuilder builder)
    {
        /// <summary>
        /// Returns an <see cref="IEndpointConventionBuilder" /> that applies conventions added to it only to endpoints
        /// for which <paramref name="predicate" /> returns <see langword="true" />.
        /// </summary>
        /// <param name="predicate">Selects which endpoints receive conventions added to the returned builder.</param>
        /// <returns>A filtered endpoint convention builder forwarding to <paramref name="builder" />.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="builder" /> or <paramref name="predicate" /> is <see langword="null" />.
        /// </exception>
        public IEndpointConventionBuilder WhereEndpoint(Func<EndpointBuilder, bool> predicate)
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNull(predicate);

            return new FilteredEndpointConventionBuilder(builder, predicate);
        }

        /// <summary>
        /// Returns an <see cref="IEndpointConventionBuilder" /> that applies conventions added to it only to endpoints
        /// whose <see cref="EndpointBuilder.Metadata" /> contains an instance of <typeparamref name="TMetadata" />.
        /// </summary>
        /// <typeparam name="TMetadata">The metadata type (for example a marker attribute or metadata record) to match.</typeparam>
        /// <returns>A filtered endpoint convention builder forwarding to <paramref name="builder" />.</returns>
        /// <remarks>
        /// Useful with <c>MapControllers()</c> when an endpoint convention such as <c>RequireIdempotencyKey()</c>,
        /// <c>WithIdempotency(...)</c>, or <c>RequireTenant()</c> should apply only to actions carrying a specific
        /// attribute: action and controller attributes are already present in <see cref="EndpointBuilder.Metadata" />
        /// when <c>MapControllers()</c> conventions run.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="builder" /> is <see langword="null" />.</exception>
        public IEndpointConventionBuilder WhereMetadata<TMetadata>()
            where TMetadata : class
        {
            Argument.IsNotNull(builder);

            return new FilteredEndpointConventionBuilder(
                builder,
                static endpoint => endpoint.Metadata.OfType<TMetadata>().Any()
            );
        }
    }

    private sealed class FilteredEndpointConventionBuilder(
        IEndpointConventionBuilder inner,
        Func<EndpointBuilder, bool> predicate
    ) : IEndpointConventionBuilder
    {
        public void Add(Action<EndpointBuilder> convention)
        {
            Argument.IsNotNull(convention);

            inner.Add(endpoint =>
            {
                if (predicate(endpoint))
                {
                    convention(endpoint);
                }
            });
        }

        public void Finally(Action<EndpointBuilder> finallyConvention)
        {
            Argument.IsNotNull(finallyConvention);

            inner.Finally(endpoint =>
            {
                if (predicate(endpoint))
                {
                    finallyConvention(endpoint);
                }
            });
        }
    }
}
