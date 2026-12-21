// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

/// <summary>Request to mint a new session chain and token pair from a verified subject.</summary>
[PublicAPI]
public sealed record SessionIssueRequest
{
    /// <summary>The verified subject produced by a credential verifier.</summary>
    public required VerifiedSubject Subject { get; init; }

    /// <summary>Lifetime class preserved across every rotation of this chain.</summary>
    public SessionLifetimeClass LifetimeClass { get; init; } = SessionLifetimeClass.Standard;

    /// <summary>Optional device metadata recorded on the session.</summary>
    public SessionDeviceMetadata? DeviceMetadata { get; init; }

    /// <summary>Optional idle lifetime override for this session.</summary>
    public TimeSpan? CustomIdleLifetime { get; init; }

    /// <summary>Optional absolute lifetime override for this session.</summary>
    public TimeSpan? CustomAbsoluteLifetime { get; init; }

    /// <summary>
    /// Optional explicit absolute expiration instant cap (useful for account-switch flows inheriting a source session's
    /// remaining deadline). When set, the store computes the remaining duration and caps the session's absolute expiry.
    /// </summary>
    public DateTimeOffset? CustomAbsoluteExpiresAt { get; init; }

    /// <summary>Optional access-token lifetime override for the initial access token.</summary>
    public TimeSpan? AccessTokenLifetime { get; init; }

    /// <summary>Optional named JWT realm (null uses the default realm).</summary>
    public string? Realm { get; init; }

    /// <summary>Optional application-owned session metadata persisted with the session and carried across rotations.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>Optional extra claims passed to token issuance and claims enrichment.</summary>
    public IReadOnlyList<Claim> AdditionalClaims { get; init; } = [];
}
