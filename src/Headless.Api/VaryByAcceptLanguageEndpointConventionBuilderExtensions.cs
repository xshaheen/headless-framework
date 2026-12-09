// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

/// <summary>
/// Extension members on <see cref="IEndpointConventionBuilder"/> that mark an endpoint's responses as varying by the
/// request's <c>Accept-Language</c> header.
/// </summary>
[PublicAPI]
public static class VaryByAcceptLanguageEndpointConventionBuilderExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>
        /// Adds <c>Accept-Language</c> to the <c>Vary</c> header of every response from the endpoint, or from every
        /// endpoint of the group, so a shared cache stores one copy per requested language. Use it on an endpoint
        /// whose body follows the request culture.
        /// </summary>
        /// <returns>The same endpoint convention builder.</returns>
        /// <remarks>
        /// The name is added before the handler runs, so response caching stores the entry per language, and again
        /// just before the response sends its headers, so a <c>Vary</c> value the handler assigns outright keeps its
        /// names and still gains <c>Accept-Language</c> once on the wire. Works on Minimal API endpoints, route groups, and
        /// <c>MapControllers()</c>, and marks an endpoint once however many of them, and its
        /// <see cref="VaryByAcceptLanguageAttribute"/>, apply. MVC's <c>[ResponseCache]</c> clears <c>Vary</c> after the
        /// first append, so mark an action that carries it with the attribute, which runs after it. It sets only the
        /// response header: ASP.NET Core output caching ignores
        /// <c>Vary</c>, so vary an output-cache policy with <c>SetVaryByHeader("Accept-Language")</c> instead.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
        public TBuilder VaryByAcceptLanguage()
        {
            Argument.IsNotNull(builder);

            builder.Add(static endpoint => AcceptLanguageVary.Apply(endpoint));

            return builder;
        }
    }
}
