// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Headless.Api;

/// <summary>
/// Extension members on <see cref="IEndpointConventionBuilder"/> that refuse cross-site requests to an endpoint.
/// </summary>
[PublicAPI]
public static class SameOriginEndpointConventionBuilderExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>
        /// Refuses, with 403 <c>g:cross_origin_request_refused</c>, every request to the endpoint, or to every endpoint
        /// of the group, that does not come from the request's own origin. Use it on an endpoint a browser reaches with
        /// the user's cookies, so a page on another site, or on a sibling subdomain, cannot act or read as the user.
        /// </summary>
        /// <param name="missingOriginPolicy">
        /// How to answer a request that carries neither <c>Origin</c> nor <c>Sec-Fetch-Site</c>, which a native app, a
        /// server, or a script sends. The default passes safe methods and refuses writes.
        /// </param>
        /// <returns>The same endpoint convention builder.</returns>
        /// <remarks>
        /// <see cref="SameOriginRequest.IsAllowed"/> decides, before model binding and the handler run. The check is
        /// exact and ignores CORS: an origin a CORS policy allows, even one of its <c>AllowedOriginTemplates</c>, is
        /// still refused. Works on Minimal API endpoints, route groups, and <c>MapControllers()</c>; for one MVC action,
        /// use <c>[RequireSameOrigin]</c> from <c>Headless.Api.Mvc</c>, which wins over this convention on that action.
        /// When a group and an endpoint inside it both call it, the endpoint's policy wins.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
        public TBuilder RequireSameOrigin(
            MissingOriginPolicy missingOriginPolicy = MissingOriginPolicy.AllowSafeMethods
        )
        {
            Argument.IsNotNull(builder);

            var requirement = new SameOriginRequirement(missingOriginPolicy);

            builder.Add(endpoint =>
            {
                // One guard per endpoint: it resolves the deciding requirement per request, so a second wrapper from a
                // group and an endpoint that both opt in would only repeat the check.
                var guarded = endpoint.Metadata.Any(static item => item is SameOriginRequirement);
                endpoint.Metadata.Add(requirement);

                if (guarded || endpoint.RequestDelegate is not { } next)
                {
                    return;
                }

                endpoint.RequestDelegate = context =>
                {
                    var deciding = context.GetEndpoint()?.Metadata is { } metadata
                        ? SameOriginGuard.Resolve(metadata) ?? requirement
                        : requirement;

                    return SameOriginRequest.IsAllowed(context.Request, deciding.MissingOriginPolicy)
                        ? next(context)
                        : SameOriginGuard.WriteRefusalAsync(context);
                };
            });

            return builder;
        }
    }

    private sealed class SameOriginRequirement(MissingOriginPolicy missingOriginPolicy) : ISameOriginMetadata
    {
        public MissingOriginPolicy MissingOriginPolicy { get; } = missingOriginPolicy;
    }
}
