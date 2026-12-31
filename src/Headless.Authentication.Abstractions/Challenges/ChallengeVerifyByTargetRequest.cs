// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Request to verify and consume the latest active challenge for a purpose and target.</summary>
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

    /// <summary>
    /// The subject's current security stamp. A challenge issued with a <see cref="ChallengeIssueRequest.SubjectStamp"/>
    /// is refused with <see cref="ChallengeVerifyFailureReason.SubjectStampChanged"/> when this differs or is
    /// <see langword="null"/>. A challenge issued without one succeeds whatever this value is, but
    /// a blank, padded, or over-long value always throws <see cref="ArgumentException"/>.
    /// </summary>
    public string? SubjectStamp { get; init; }
}
