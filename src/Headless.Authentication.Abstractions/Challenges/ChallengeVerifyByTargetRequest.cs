// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Request to verify and consume the latest active challenge for a purpose and target.</summary>
[PublicAPI]
public sealed record ChallengeVerifyByTargetRequest
{
    /// <summary>Expected purpose string.</summary>
    public required string Purpose { get; init; }

    /// <summary>Target identifier (e.g., normalized email or phone number).</summary>
    public required string Target { get; init; }

    /// <summary>Plaintext secret supplied by the caller.</summary>
    public required string Secret { get; init; }

    /// <summary>
    /// Optional tenant constraint. When <see langword="null"/>, lookup matches challenges across tenants (or host-scoped)
    /// so pre-tenant sign-in can discover the challenge's tenant.
    /// </summary>
    public string? TenantId { get; init; }
}
