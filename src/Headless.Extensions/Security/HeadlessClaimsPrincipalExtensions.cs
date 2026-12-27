// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Principal;
using Headless.Checks;
using Headless.Security;
using AccountId = Headless.Primitives.AccountId;
using UserId = Headless.Primitives.UserId;

namespace System.Security.Claims;

/// <summary>Extensions for reading well-known claims and mutating identities on <see cref="ClaimsPrincipal"/> and <see cref="ClaimsIdentity"/>.</summary>
public static class HeadlessClaimsPrincipalExtensions
{
    /// <summary>Determines whether <paramref name="principal"/> has an identity authenticated with the given scheme.</summary>
    /// <param name="principal">The principal to inspect.</param>
    /// <param name="authenticationScheme">The authentication scheme (identity <c>AuthenticationType</c>) to look for.</param>
    /// <returns><see langword="true"/> when an authenticated identity with a matching authentication type exists; otherwise <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="principal"/> or <paramref name="authenticationScheme"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="authenticationScheme"/> is empty or whitespace.</exception>
    public static bool IsSignedIn(this ClaimsPrincipal principal, string authenticationScheme)
    {
        Argument.IsNotNull(principal);
        Argument.IsNotNullOrWhiteSpace(authenticationScheme);

        return principal.Identities.Any(i =>
            i.IsAuthenticated && string.Equals(i.AuthenticationType, authenticationScheme, StringComparison.Ordinal)
        );
    }

    /// <summary>Adds <paramref name="claim"/> to <paramref name="claimsIdentity"/> only if no claim of the same type already exists.</summary>
    /// <param name="claimsIdentity">The identity to add the claim to.</param>
    /// <param name="claim">The claim to add.</param>
    /// <returns>The same <paramref name="claimsIdentity"/> instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="claimsIdentity"/> or <paramref name="claim"/> is <see langword="null"/>.</exception>
    public static ClaimsIdentity AddIfNotContains(this ClaimsIdentity claimsIdentity, Claim claim)
    {
        Argument.IsNotNull(claimsIdentity);
        Argument.IsNotNull(claim);

        if (!claimsIdentity.Claims.Any(x => string.Equals(x.Type, claim.Type, StringComparison.OrdinalIgnoreCase)))
        {
            claimsIdentity.AddClaim(claim);
        }

        return claimsIdentity;
    }

    /// <summary>Removes every owned claim of the same type as <paramref name="claim"/> and then adds <paramref name="claim"/>.</summary>
    /// <param name="claimsIdentity">The identity to update.</param>
    /// <param name="claim">The replacement claim.</param>
    /// <returns>The same <paramref name="claimsIdentity"/> instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="claimsIdentity"/> or <paramref name="claim"/> is <see langword="null"/>.</exception>
    public static ClaimsIdentity AddOrReplace(this ClaimsIdentity claimsIdentity, Claim claim)
    {
        Argument.IsNotNull(claimsIdentity);
        Argument.IsNotNull(claim);

        foreach (var x in claimsIdentity.FindAll(claim.Type).ToList())
        {
            claimsIdentity.TryRemoveClaim(x);
        }

        claimsIdentity.AddClaim(claim);

        return claimsIdentity;
    }

    /// <summary>Removes all owned claims of the given <paramref name="claimType"/> from <paramref name="claimsIdentity"/>.</summary>
    /// <param name="claimsIdentity">The identity to update.</param>
    /// <param name="claimType">The claim type to remove.</param>
    /// <returns>The same <paramref name="claimsIdentity"/> instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="claimsIdentity"/> or <paramref name="claimType"/> is <see langword="null"/>.</exception>
    public static ClaimsIdentity RemoveAll(this ClaimsIdentity claimsIdentity, string claimType)
    {
        Argument.IsNotNull(claimsIdentity);
        Argument.IsNotNull(claimType);

        foreach (var x in claimsIdentity.FindAll(claimType).ToList())
        {
            claimsIdentity.TryRemoveClaim(x);
        }

        return claimsIdentity;
    }

    /// <summary>
    /// Adds <paramref name="identity"/> to <paramref name="principal"/> unless an identity with the same non-empty
    /// authentication type already exists.
    /// </summary>
    /// <param name="principal">The principal to add the identity to.</param>
    /// <param name="identity">The identity to add.</param>
    /// <returns>The same <paramref name="principal"/> instance, for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="principal"/> or <paramref name="identity"/> is <see langword="null"/>.</exception>
    public static ClaimsPrincipal AddIdentityIfNotContains(this ClaimsPrincipal principal, ClaimsIdentity identity)
    {
        Argument.IsNotNull(principal);
        Argument.IsNotNull(identity);

        if (
            string.IsNullOrEmpty(identity.AuthenticationType)
            || !principal.Identities.Any(x =>
                string.Equals(x.AuthenticationType, identity.AuthenticationType, StringComparison.Ordinal)
            )
        )
        {
            principal.AddIdentity(identity);
        }

        return principal;
    }

    private static Claim? _FindFirstAuthenticatedClaim(ClaimsPrincipal? principal, string claimType)
    {
        if (principal is null)
        {
            return null;
        }

        ClaimsIdentity? primary = null;

        if (principal.Identity is ClaimsIdentity { IsAuthenticated: true } primaryIdentity)
        {
            primary = primaryIdentity;

            if (primaryIdentity.FindFirst(claimType) is { } primaryClaim)
            {
                return primaryClaim;
            }
        }

        foreach (var identity in principal.Identities)
        {
            if (!identity.IsAuthenticated || ReferenceEquals(identity, primary))
            {
                continue;
            }

            if (identity.FindFirst(claimType) is { } claim)
            {
                return claim;
            }
        }

        return null;
    }

    extension(ClaimsPrincipal? principal)
    {
        /// <summary>Reads the account type claim from an authenticated identity on <paramref name="principal"/>.</summary>
        /// <returns>The account type, or <see langword="null"/> when <paramref name="principal"/> has no authenticated identity or the claim is absent.</returns>
        public string? GetAccountType()
        {
            return _FindFirstAuthenticatedClaim(principal, UserClaimTypes.AccountType)?.Value;
        }

        /// <summary>Reads all role claims from authenticated identities on <paramref name="principal"/>.</summary>
        /// <returns>The set of role values, or an empty set when <paramref name="principal"/> is <see langword="null"/>, unauthenticated, or has no role claims.</returns>
        public ImmutableHashSet<string> GetRoles()
        {
            if (principal is null)
            {
                return ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);
            }

            // A plain loop over authenticated identities' claims, with the builder created only once a role claim
            // appears: role checks run per request, and most principals carry few or no role claims.
            ImmutableHashSet<string>.Builder? roles = null;

            foreach (var identity in principal.Identities)
            {
                if (!identity.IsAuthenticated)
                {
                    continue;
                }

                foreach (var claim in identity.Claims)
                {
                    if (string.Equals(claim.Type, UserClaimTypes.Roles, StringComparison.OrdinalIgnoreCase))
                    {
                        roles ??= ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
                        roles.Add(claim.Value);
                    }
                }
            }

            return roles?.ToImmutable() ?? ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);
        }

        /// <summary>Reads the tenant id claim from an authenticated identity on <paramref name="principal"/>.</summary>
        /// <returns>The tenant id, or <see langword="null"/> when <paramref name="principal"/> has no authenticated identity or the claim is absent.</returns>
        public string? GetTenantId()
        {
            return _FindFirstAuthenticatedClaim(principal, UserClaimTypes.TenantId)?.Value;
        }

        /// <summary>Reads the user id claim from an authenticated identity on <paramref name="principal"/>, if present and parseable.</summary>
        /// <returns>The parsed <see cref="UserId"/>, or <see langword="null"/> when the claim is absent, unauthenticated, or cannot be parsed.</returns>
        public UserId? GetUserId()
        {
            var id = _FindFirstAuthenticatedClaim(principal, UserClaimTypes.UserId)?.Value;

            if (id is null)
            {
                return null;
            }

            return UserId.TryParse(id, CultureInfo.InvariantCulture, out var userId) ? userId : null;
        }

        /// <summary>Reads the user id claim from an authenticated identity on <paramref name="principal"/>, requiring it to be present and parseable.</summary>
        /// <returns>The parsed <see cref="UserId"/>.</returns>
        /// <exception cref="InvalidOperationException">Thrown when the user id claim is absent, unauthenticated, or cannot be parsed.</exception>
        public UserId GetRequiredUserId()
        {
            return principal.GetUserId() ?? throw new InvalidOperationException("User id is not found.");
        }

        /// <summary>Reads the account id claim from an authenticated identity on <paramref name="principal"/>, if present and parseable.</summary>
        /// <returns>The parsed <see cref="AccountId"/>, or <see langword="null"/> when the claim is absent, unauthenticated, or cannot be parsed.</returns>
        public AccountId? GetAccountId()
        {
            var id = _FindFirstAuthenticatedClaim(principal, UserClaimTypes.AccountId)?.Value;

            if (id is null)
            {
                return null;
            }

            return AccountId.TryParse(id, CultureInfo.InvariantCulture, out var accountId) ? accountId : null;
        }

        /// <summary>Reads the account id claim from an authenticated identity on <paramref name="principal"/>, requiring it to be present and parseable.</summary>
        /// <returns>The parsed <see cref="AccountId"/>.</returns>
        /// <exception cref="InvalidOperationException">Thrown when the account id claim is absent, unauthenticated, or cannot be parsed.</exception>
        public AccountId GetRequiredAccountId()
        {
            return principal.GetAccountId() ?? throw new InvalidOperationException("Account id is not found.");
        }

        /// <summary>Reads the edition id claim from an authenticated identity on <paramref name="principal"/>.</summary>
        /// <returns>The edition id, or <see langword="null"/> when <paramref name="principal"/> has no authenticated identity or the claim is absent.</returns>
        public string? GetEditionId()
        {
            return _FindFirstAuthenticatedClaim(principal, UserClaimTypes.EditionId)?.Value;
        }

        /// <summary>Reads the session id claim from an authenticated identity on <paramref name="principal"/>.</summary>
        /// <returns>The session id, or <see langword="null"/> when <paramref name="principal"/> has no authenticated identity or the claim is absent.</returns>
        public string? GetSessionId()
        {
            return _FindFirstAuthenticatedClaim(principal, JwtClaimTypes.SessionId)?.Value;
        }
    }
}

/// <summary>Extensions for reading well-known claims from an authenticated <see cref="IIdentity"/>.</summary>
public static class HeadlessIdentityClaimsExtensions
{
    extension(IIdentity identity)
    {
        /// <summary>Reads the user id claim from <paramref name="identity"/> when authenticated, if present and parseable.</summary>
        /// <returns>The parsed <see cref="UserId"/>, or <see langword="null"/> when unauthenticated, absent, or unparseable.</returns>
        public UserId? GetUserId()
        {
            var id = identity is ClaimsIdentity { IsAuthenticated: true } claimsIdentity
                ? claimsIdentity.FindFirst(UserClaimTypes.UserId)?.Value
                : null;

            if (id is null)
            {
                return null;
            }

            return UserId.TryParse(id, CultureInfo.InvariantCulture, out var userId) ? userId : null;
        }

        /// <summary>Reads the user id claim from <paramref name="identity"/>, requiring it to be authenticated, present, and parseable.</summary>
        /// <returns>The parsed <see cref="UserId"/>.</returns>
        /// <exception cref="InvalidOperationException">Thrown when the user id claim is absent, unauthenticated, or cannot be parsed.</exception>
        public UserId GetRequiredUserId()
        {
            return identity.GetUserId() ?? throw new InvalidOperationException("User id is not found.");
        }

        /// <summary>Reads the account id claim from <paramref name="identity"/> when authenticated, if present and parseable.</summary>
        /// <returns>The parsed <see cref="AccountId"/>, or <see langword="null"/> when unauthenticated, absent, or unparseable.</returns>
        public AccountId? GetAccountId()
        {
            var id = identity is ClaimsIdentity { IsAuthenticated: true } claimsIdentity
                ? claimsIdentity.FindFirst(UserClaimTypes.AccountId)?.Value
                : null;

            if (id is null)
            {
                return null;
            }

            return AccountId.TryParse(id, CultureInfo.InvariantCulture, out var accountId) ? accountId : null;
        }

        /// <summary>Reads the account id claim from <paramref name="identity"/>, requiring it to be authenticated, present, and parseable.</summary>
        /// <returns>The parsed <see cref="AccountId"/>.</returns>
        /// <exception cref="InvalidOperationException">Thrown when the account id claim is absent, unauthenticated, or cannot be parsed.</exception>
        public AccountId GetRequiredAccountId()
        {
            return identity.GetAccountId() ?? throw new InvalidOperationException("Account id is not found.");
        }

        /// <summary>Reads the edition id claim from <paramref name="identity"/> when authenticated.</summary>
        /// <returns>The edition id, or <see langword="null"/> when unauthenticated or absent.</returns>
        public string? GetEditionId()
        {
            return identity is ClaimsIdentity { IsAuthenticated: true } claimsIdentity
                ? claimsIdentity.FindFirst(UserClaimTypes.EditionId)?.Value
                : null;
        }

        /// <summary>Reads the session id claim from <paramref name="identity"/> when authenticated.</summary>
        /// <returns>The session id, or <see langword="null"/> when unauthenticated or absent.</returns>
        public string? GetSessionId()
        {
            return identity is ClaimsIdentity { IsAuthenticated: true } claimsIdentity
                ? claimsIdentity.FindFirst(JwtClaimTypes.SessionId)?.Value
                : null;
        }

        /// <summary>Reads the tenant id claim from <paramref name="identity"/> when authenticated.</summary>
        /// <returns>The tenant id, or <see langword="null"/> when unauthenticated or absent.</returns>
        public string? GetTenantId()
        {
            return identity is ClaimsIdentity { IsAuthenticated: true } claimsIdentity
                ? claimsIdentity.FindFirst(UserClaimTypes.TenantId)?.Value
                : null;
        }
    }
}
