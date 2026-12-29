// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Security.Claims;
using Headless.Checks;
using Headless.Context;
using Headless.Security;
using AccountId = Headless.Primitives.AccountId;
using UserId = Headless.Primitives.UserId;

namespace Headless.Testing;

/// <summary>
/// Mutable <see cref="ICurrentUser"/> implementation for tests that mirrors production
/// <c>PrincipalCurrentUser</c> semantics: identity properties and <see cref="Roles"/> are gated on
/// <see cref="IsAuthenticated"/>, setting <see cref="Principal"/> derives default identity values from its claims,
/// and configuring properties without an explicit principal synthesizes a matching <see cref="ClaimsPrincipal"/>.
/// </summary>
public sealed class TestCurrentUser : ICurrentUser
{
    private static readonly IReadOnlySet<string> _EmptyRoles = ImmutableHashSet<string>.Empty.WithComparer(
        StringComparer.Ordinal
    );

    private ClaimsPrincipal? _explicitPrincipal;
    private bool? _isAuthenticated;
    private UserId? _userId;
    private string? _accountType;
    private AccountId? _accountId;

    /// <summary>
    /// The claims principal for the current user. When not explicitly assigned, synthesized from
    /// <see cref="IsAuthenticated"/>, <see cref="UserId"/>, <see cref="AccountId"/>, <see cref="AccountType"/>, and
    /// <see cref="WritableRoles"/> so <see cref="ICurrentUser.FindClaim"/> and <see cref="ICurrentUser.FindClaims"/>
    /// stay consistent.
    /// </summary>
    public ClaimsPrincipal Principal
    {
        get => _explicitPrincipal ?? _SynthesizePrincipal();
        set => _explicitPrincipal = Argument.IsNotNull(value);
    }

    /// <summary>
    /// Controls whether the user is considered authenticated. When not explicitly set, reflects whether any identity
    /// on <see cref="Principal"/> is authenticated.
    /// </summary>
    public bool IsAuthenticated
    {
        get => _isAuthenticated ?? _HasAuthenticatedIdentity(_explicitPrincipal);
        set => _isAuthenticated = value;
    }

    private static bool _HasAuthenticatedIdentity(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return false;
        }

        foreach (var identity in principal.Identities)
        {
            if (identity.IsAuthenticated)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The current user's identifier, or <see langword="null"/> when not authenticated or not set.
    /// </summary>
    public UserId? UserId
    {
        get => IsAuthenticated ? _userId ?? _explicitPrincipal?.GetUserId() : null;
        set => _userId = value;
    }

    /// <summary>
    /// The account type discriminator, or <see langword="null"/> when not authenticated or not set.
    /// </summary>
    public string? AccountType
    {
        get => IsAuthenticated ? _accountType ?? _explicitPrincipal?.GetAccountType() : null;
        set => _accountType = value;
    }

    /// <summary>
    /// The current user's account identifier, or <see langword="null"/> when not authenticated or not set.
    /// </summary>
    public AccountId? AccountId
    {
        get => IsAuthenticated ? _accountId ?? _explicitPrincipal?.GetAccountId() : null;
        set => _accountId = value;
    }

    /// <summary>
    /// Read-only view of the active roles (from <see cref="WritableRoles"/> and any role claims on
    /// <see cref="Principal"/>), or an empty set when not authenticated. Uses ordinal (case-sensitive) comparison,
    /// matching the production <c>ICurrentUser</c> contract.
    /// </summary>
    public IReadOnlySet<string> Roles
    {
        get
        {
            if (!IsAuthenticated)
            {
                return _EmptyRoles;
            }

            if (_explicitPrincipal is null)
            {
                return WritableRoles;
            }

            var principalRoles = _explicitPrincipal.GetRoles();

            if (principalRoles.Count == 0)
            {
                return WritableRoles;
            }

            if (WritableRoles.Count == 0)
            {
                return principalRoles;
            }

            var combined = new HashSet<string>(principalRoles, StringComparer.Ordinal);
            combined.UnionWith(WritableRoles);
            return combined;
        }
    }

    /// <summary>
    /// Mutable role set. Add or remove roles here to control what <see cref="Roles"/> returns when authenticated.
    /// Uses ordinal string comparison.
    /// </summary>
    public HashSet<string> WritableRoles { get; } = [with(StringComparer.Ordinal)];

    private ClaimsPrincipal _SynthesizePrincipal()
    {
        if (!IsAuthenticated)
        {
            return new ClaimsPrincipal();
        }

        List<Claim> claims = [];

        if (_userId is { } userId)
        {
            claims.Add(new Claim(UserClaimTypes.UserId, userId.ToString()));
        }

        if (_accountType is not null)
        {
            claims.Add(new Claim(UserClaimTypes.AccountType, _accountType));
        }

        if (_accountId is { } accountId)
        {
            claims.Add(new Claim(UserClaimTypes.AccountId, accountId.ToString()));
        }

        foreach (var role in WritableRoles)
        {
            claims.Add(new Claim(UserClaimTypes.Roles, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Test"));
    }
}
