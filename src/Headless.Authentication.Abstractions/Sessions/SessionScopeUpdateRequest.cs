// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: session scope/metadata update request and result.

/// <summary>
/// Request to update tenant/account scope or application metadata on an active session chain (e.g., workspace switch
/// or security-stamp adoption) while preserving <see cref="SessionRecord.AbsoluteExpiresAt"/> and
/// <see cref="SessionRecord.FactorProofs"/>.
/// </summary>
[PublicAPI]
public sealed record SessionScopeUpdateRequest
{
    public required Guid SessionId { get; init; }

    /// <summary>When <see langword="true"/>, replaces <see cref="SessionRecord.TenantId"/> with <see cref="TenantId"/>.</summary>
    public bool UpdateTenantId { get; init; }

    public string? TenantId { get; init; }

    /// <summary>When <see langword="true"/>, replaces <see cref="SessionRecord.AccountId"/> with <see cref="AccountId"/>.</summary>
    public bool UpdateAccountId { get; init; }

    public string? AccountId { get; init; }

    /// <summary>When <see langword="true"/>, replaces <see cref="SessionRecord.AccountType"/> with <see cref="AccountType"/>.</summary>
    public bool UpdateAccountType { get; init; }

    public string? AccountType { get; init; }

    /// <summary>Metadata keys to upsert onto the session.</summary>
    public IReadOnlyDictionary<string, string>? MetadataUpdates { get; init; }

    /// <summary>Metadata keys to remove from the session.</summary>
    public IReadOnlyList<string>? MetadataKeysToRemove { get; init; }

    /// <summary>When <see langword="true"/>, mints a fresh access JWT reflecting the updated scope.</summary>
    public bool MintAccessToken { get; init; } = true;

    public TimeSpan? AccessTokenLifetime { get; init; }

    public string? Realm { get; init; }

    public IReadOnlyList<Claim> AdditionalClaims { get; init; } = [];
}

/// <summary>Result of updating scope or metadata on an active session.</summary>
[PublicAPI]
public sealed record SessionScopeUpdateResult
{
    public required SessionRecord Session { get; init; }
    public AccessTokenIssued? AccessToken { get; init; }
}
