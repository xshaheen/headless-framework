// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Result of issuing a verification challenge, containing the plaintext secret to deliver out-of-band.</summary>
[PublicAPI]
public sealed record ChallengeIssued
{
    /// <summary>Unique identifier of the challenge.</summary>
    public required Guid ChallengeId { get; init; }

    /// <summary>
    /// The plaintext secret to deliver to the user. For <see cref="ChallengeSecretKind.OpaqueToken"/>, this is a
    /// self-describing token (<c>{challengeId}.{secret}</c>) that can be verified directly without passing the id separately.
    /// Never log this value.
    /// </summary>
    public required string Secret { get; init; }

    /// <summary>Purpose string bound to this challenge.</summary>
    public required string Purpose { get; init; }

    /// <summary>Target identifier for this challenge.</summary>
    public required string Target { get; init; }

    /// <summary>Optional tenant identifier bound to this challenge.</summary>
    public string? TenantId { get; init; }

    /// <summary>Optional subject identifier bound to this challenge.</summary>
    public string? SubjectId { get; init; }

    /// <summary>Store-clock instant at which the challenge expires.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Maximum number of verification attempts allowed.</summary>
    public required int MaxAttempts { get; init; }
}
