// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

/// <summary>
/// Extension members on <see cref="IEndpointConventionBuilder" /> for forwarding endpoint conventions to only a subset
/// of endpoints, such as MVC controller actions or Minimal API handlers carrying (or omitting) a marker attribute or
/// metadata item.
/// </summary>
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
        /// Useful with <c>MapControllers()</c> or a route group when an endpoint convention such as
        /// <c>WithIdempotency(...)</c>, <c>RequireTenant()</c>, or <c>RequireRateLimiting(...)</c> should apply only to
        /// endpoints carrying a specific attribute or metadata item. It sees action and controller attributes, and the
        /// attributes on a Minimal API handler method. Metadata that an inner group or the endpoint itself adds with
        /// <c>WithMetadata(...)</c> is added after the outer group's conventions run, so only
        /// <see cref="IEndpointConventionBuilder.Finally" /> on the returned builder sees it, when no convention was added
        /// to that builder before.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="builder" /> is <see langword="null" />.</exception>
        public IEndpointConventionBuilder WhereMetadata<TMetadata>()
            where TMetadata : class
        {
            Argument.IsNotNull(builder);

            return new FilteredEndpointConventionBuilder(builder, _HasMetadata<TMetadata>);
        }

        /// <summary>
        /// Returns an <see cref="IEndpointConventionBuilder" /> that applies conventions added to it only to endpoints
        /// whose <see cref="EndpointBuilder.Metadata" /> contains an instance of <typeparamref name="TMetadata" />
        /// matching <paramref name="predicate" />.
        /// </summary>
        /// <typeparam name="TMetadata">The metadata type to inspect.</typeparam>
        /// <param name="predicate">Returns <see langword="true" /> when a metadata instance matches.</param>
        /// <returns>A filtered endpoint convention builder forwarding to <paramref name="builder" />.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="builder" /> or <paramref name="predicate" /> is <see langword="null" />.
        /// </exception>
        public IEndpointConventionBuilder WhereMetadata<TMetadata>(Func<TMetadata, bool> predicate)
            where TMetadata : class
        {
            Argument.IsNotNull(builder);
            Argument.IsNotNull(predicate);

            return new FilteredEndpointConventionBuilder(builder, endpoint => _MatchesMetadata(endpoint, predicate));
        }

        /// <summary>
        /// Returns an <see cref="IEndpointConventionBuilder" /> that applies conventions added to it only to endpoints
        /// whose <see cref="EndpointBuilder.Metadata" /> does not contain an instance of
        /// <typeparamref name="TMetadata" />.
        /// </summary>
        /// <typeparam name="TMetadata">The metadata type that excludes an endpoint.</typeparam>
        /// <returns>A filtered endpoint convention builder forwarding to <paramref name="builder" />.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder" /> is <see langword="null" />.</exception>
        public IEndpointConventionBuilder WithoutMetadata<TMetadata>()
            where TMetadata : class
        {
            Argument.IsNotNull(builder);

            return new FilteredEndpointConventionBuilder(builder, static endpoint =>
                !_HasMetadata<TMetadata>(endpoint)
            );
        }
    }

    private static bool _HasMetadata<TMetadata>(EndpointBuilder endpoint)
        where TMetadata : class
    {
        return _MatchesMetadata<TMetadata>(endpoint, static _ => true);
    }

    private static bool _MatchesMetadata<TMetadata>(EndpointBuilder endpoint, Func<TMetadata, bool> predicate)
        where TMetadata : class
    {
        var metadata = endpoint.Metadata;

        for (var i = 0; i < metadata.Count; i++)
        {
            if (metadata[i] is TMetadata item && predicate(item))
            {
                return true;
            }
        }

        // ASP.NET Core adds the attributes of a Minimal API handler after its groups' conventions run. The handler's
        // method is there from the start, so its attributes are read from it.
        for (var i = 0; i < metadata.Count; i++)
        {
            if (
                metadata[i] is MethodInfo handler
                && handler.GetCustomAttributes(inherit: true).Any(x => x is TMetadata item && predicate(item))
            )
            {
                return true;
            }
        }

        return false;
    }

    private sealed class FilteredEndpointConventionBuilder(
        IEndpointConventionBuilder inner,
        Func<EndpointBuilder, bool> predicate
    ) : IEndpointConventionBuilder
    {
        private readonly ConditionalWeakTable<EndpointBuilder, MatchRecord> _matches = [];
        private bool _evaluationRegistered;

        public void Add(Action<EndpointBuilder> convention)
        {
            Argument.IsNotNull(convention);
            _EnsureEvaluationRegistered();

            inner.Add(endpoint =>
            {
                if (_matches.TryGetValue(endpoint, out var record) && record.Matched)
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
                // Reuse the eligibility captured before any Add or earlier Finally convention on this filtered
                // builder mutated the filtered metadata.
                var matched = _matches.GetValue(endpoint, _Evaluate).Matched;

                if (matched)
                {
                    finallyConvention(endpoint);
                }
            });
        }

        private MatchRecord _Evaluate(EndpointBuilder endpoint) =>
            predicate(endpoint) ? MatchRecord.True : MatchRecord.False;

        private void _EnsureEvaluationRegistered()
        {
            if (_evaluationRegistered)
            {
                return;
            }

            _evaluationRegistered = true;
            inner.Add(endpoint => _matches.AddOrUpdate(endpoint, _Evaluate(endpoint)));
        }

        private sealed class MatchRecord(bool matched)
        {
            public static MatchRecord True { get; } = new(matched: true);
            public static MatchRecord False { get; } = new(matched: false);

            public bool Matched { get; } = matched;
        }
    }
}
