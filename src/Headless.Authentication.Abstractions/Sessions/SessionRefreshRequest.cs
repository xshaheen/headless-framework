// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

/// <summary>Request to rotate a session using a previously issued refresh token.</summary>
[PublicAPI]
public sealed record SessionRefreshRequest
{
    /// <summary>Opaque HMAC-signed refresh token presented by the client.</summary>
    public required string RefreshToken { get; init; }

    /// <summary>Optional updated device metadata merged onto the session.</summary>
    public SessionDeviceMetadata? DeviceMetadata { get; init; }

    /// <summary>Optional per-request idle lifetime override (e.g., from dynamic runtime settings).</summary>
    public TimeSpan? CustomIdleLifetime { get; init; }

    /// <summary>Optional per-request grace window override (e.g., from dynamic runtime settings).</summary>
    public TimeSpan? CustomGraceWindow { get; init; }

    /// <summary>Optional per-request access token lifetime override.</summary>
    public TimeSpan? AccessTokenLifetime { get; init; }

    /// <summary>Optional named JWT realm (null uses the default realm).</summary>
    public string? Realm { get; init; }

    /// <summary>Optional metadata entries to merge onto the session during rotation.</summary>
    public IReadOnlyDictionary<string, string>? MetadataUpdates { get; init; }

    /// <summary>Optional extra claims forwarded to claims enrichment when minting the new access token.</summary>
    public IReadOnlyList<Claim> AdditionalClaims { get; init; } = [];
}
