// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;

namespace Headless.Authentication;

/// <summary>Request to rotate a session using a previously issued refresh token.</summary>
[PublicAPI]
public sealed record SessionRefreshRequest
{
    /// <summary>Opaque HMAC-signed refresh token presented by the client.</summary>
    public required string RefreshToken { get; init; }

    /// <summary>Optional updated device metadata for the refresh request.</summary>
    public SessionDeviceMetadata? DeviceMetadata { get; init; }

    /// <summary>Optional extra claims forwarded to claims enrichment when minting the new access token.</summary>
    public IReadOnlyList<Claim> AdditionalClaims { get; init; } = [];
}
