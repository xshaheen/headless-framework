// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Request to verify and consume a challenge by its identifier.</summary>
public sealed record ChallengeVerifyRequest
{
    /// <summary>Identifier of the challenge to verify.</summary>
    public required Guid ChallengeId { get; init; }

    /// <summary>Expected purpose string; verification fails if it does not match the stored purpose.</summary>
    public required string Purpose { get; init; }

    /// <summary>Plaintext secret supplied by the caller.</summary>
    public required string Secret { get; init; }

    /// <summary>
    /// Optional tenant constraint. When <see langword="null"/>, lookup runs before a tenant is ambient and returns the
    /// challenge's stored <see cref="ChallengeRecord.TenantId"/> on success.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// Optional expected target checked before incrementing attempts or consuming the challenge. When supplied and it
    /// does not match <see cref="ChallengeRecord.Target"/>, verification returns
    /// <see cref="ChallengeVerifyFailureReason.TargetMismatch"/> without mutating the challenge.
    /// </summary>
    public string? ExpectedTarget { get; init; }

    /// <summary>
    /// The subject's current security stamp. A challenge issued with a <see cref="ChallengeIssueRequest.SubjectStamp"/>
    /// is refused with <see cref="ChallengeVerifyFailureReason.SubjectStampChanged"/> when this differs or is
    /// <see langword="null"/>. A challenge issued without one succeeds whatever this value is, but
    /// a blank, padded, or over-long value always throws <see cref="ArgumentException"/>.
    /// </summary>
    public string? SubjectStamp { get; init; }
}
