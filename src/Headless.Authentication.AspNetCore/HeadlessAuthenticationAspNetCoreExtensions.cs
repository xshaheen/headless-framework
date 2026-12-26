// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using System.Text.Json;
using Headless.Api;
using Headless.Authentication.AspNetCore;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: separate static holders per extended type to satisfy CA1708.

/// <summary>Authorization policy builder extensions for step-up authentication.</summary>
[PublicAPI]
public static class HeadlessAuthenticationPolicyBuilderExtensions
{
    extension(AuthorizationPolicyBuilder builder)
    {
        /// <summary>Adds a <see cref="StepUpAuthorizationRequirement"/> to the authorization policy.</summary>
        public AuthorizationPolicyBuilder RequireStepUp(
            AssuranceLevel minimumAssurance = AssuranceLevel.Aal2,
            TimeSpan? maxAge = null,
            bool requireAllMethods = false,
            params string[] requiredMethods
        )
        {
            Argument.IsNotNull(builder);

            builder.RequireAuthenticatedUser();
            builder.AddRequirements(
                new StepUpAuthorizationRequirement(
                    new StepUpRequirement
                    {
                        MinimumAssurance = minimumAssurance,
                        RequiredMethods = requiredMethods ?? [],
                        RequireAllMethods = requireAllMethods,
                        MaxAge = maxAge,
                    }
                )
            );

            return builder;
        }

        /// <summary>Adds a <see cref="DisallowImpersonationRequirement"/> rejecting callers with an <c>act</c> claim.</summary>
        public AuthorizationPolicyBuilder RequireNonImpersonatedSession()
        {
            Argument.IsNotNull(builder);

            builder.RequireAuthenticatedUser();
            builder.AddRequirements(new DisallowImpersonationRequirement());
            return builder;
        }
    }
}

/// <summary>Minimal API endpoint convention extensions for step-up authentication.</summary>
[PublicAPI]
public static class HeadlessAuthenticationEndpointConventionExtensions
{
    extension<TBuilder>(TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        /// <summary>
        /// Requires the caller's session to satisfy the specified step-up assurance, methods, and freshness.
        /// </summary>
        /// <remarks>
        /// It adds to the policy the endpoint names, or to the app's default policy when it names none. The fallback policy
        /// does not apply.
        /// </remarks>
        public TBuilder RequireStepUp(
            AssuranceLevel minimumAssurance = AssuranceLevel.Aal2,
            TimeSpan? maxAge = null,
            bool requireAllMethods = false,
            params string[] requiredMethods
        )
        {
            Argument.IsNotNull(builder);

            var policy = new AuthorizationPolicyBuilder()
                .RequireStepUp(minimumAssurance, maxAge, requireAllMethods, requiredMethods)
                .Build();

            return builder.RequireBesidePolicy(policy.Requirements);
        }

        /// <summary>
        /// Rejects callers acting through an impersonation session (carrying an RFC 8693 <c>act</c> claim).
        /// </summary>
        /// <remarks>
        /// It adds to the policy the endpoint names, or to the app's default policy when it names none. The fallback policy
        /// does not apply.
        /// </remarks>
        public TBuilder RequireNonImpersonatedSession()
        {
            Argument.IsNotNull(builder);

            var policy = new AuthorizationPolicyBuilder().RequireNonImpersonatedSession().Build();

            return builder.RequireBesidePolicy(policy.Requirements);
        }

        /// <summary>
        /// Refuses requests unless they come from the API's own origin or a trusted same-site origin configured in
        /// <see cref="SameOriginOptions"/>, answering HTTP 403 ProblemDetails. Apply to cookie-authenticating endpoints
        /// such as refresh and logout.
        /// </summary>
        public TBuilder RequireSameOrigin()
        {
            Argument.IsNotNull(builder);

            return builder
                .WithMetadata(new RequireSameOriginAttribute())
                .AddEndpointFilter(new SameOriginEndpointFilter());
        }
    }
}

/// <summary>Endpoint route builder extensions for JWKS publication.</summary>
[PublicAPI]
public static class HeadlessAuthenticationEndpointRouteBuilderExtensions
{
    extension(IEndpointRouteBuilder endpoints)
    {
        /// <summary>
        /// Maps a public GET JWKS endpoint serving <see cref="IJwksProvider.GetJwksAsync"/> for the default or named
        /// JWT <paramref name="realm"/> (asymmetric public keys only; symmetric secrets are never published) with
        /// <c>application/jwk-set+json</c>.
        /// </summary>
        public IEndpointConventionBuilder MapHeadlessJwks(
            string pattern = "/.well-known/jwks.json",
            string? realm = null,
            TimeSpan? cacheDuration = null
        )
        {
            Argument.IsNotNull(endpoints);
            Argument.IsNotNullOrWhiteSpace(pattern);

            var maxAgeSeconds = cacheDuration is { } duration ? Math.Max(0, (int)duration.TotalSeconds) : 300;
            var cacheControl = string.Create(CultureInfo.InvariantCulture, $"public, max-age={maxAgeSeconds}");

            return endpoints
                .MapGet(
                    pattern,
                    async (IJwksProvider provider, HttpContext context, CancellationToken cancellationToken) =>
                    {
                        var document = await provider.GetJwksAsync(realm, cancellationToken).ConfigureAwait(false);
                        context.Response.Headers.CacheControl = cacheControl;
                        return Results.Json(document, contentType: "application/jwk-set+json; charset=utf-8");
                    }
                )
                .AllowAnonymous();
        }
    }
}

/// <summary><see cref="ClaimsPrincipal"/> extensions for reading Headless session and RFC 8693 actor claims.</summary>
[PublicAPI]
public static class HeadlessAuthenticationPrincipalExtensions
{
    extension(ClaimsPrincipal principal)
    {
        /// <summary>Extracts the Headless session identifier (<c>sid</c> claim) from <paramref name="principal"/>.</summary>
        public bool TryGetSessionId(out Guid sessionId)
        {
            Argument.IsNotNull(principal);

            var raw = principal.FindFirst(JwtClaimTypes.SessionId)?.Value;
            return Guid.TryParse(raw, out sessionId) && sessionId != Guid.Empty;
        }

        /// <summary>Gets whether <paramref name="principal"/> carries an RFC 8693 <c>act</c> impersonation claim.</summary>
        public bool IsImpersonating()
        {
            Argument.IsNotNull(principal);
            return !string.IsNullOrWhiteSpace(principal.FindFirst(JwtClaimTypes.Actor)?.Value);
        }

        /// <summary>Parses the RFC 8693 <c>act</c> claim on <paramref name="principal"/>, or returns <see langword="null"/>.</summary>
        public ActorClaim? GetActorClaim()
        {
            Argument.IsNotNull(principal);

            var raw = principal.FindFirst(JwtClaimTypes.Actor)?.Value;

            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            try
            {
                return AuthenticationJsonSerializer.DeserializeActorClaim(raw);
            }
            catch (JsonException)
            {
                return null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
