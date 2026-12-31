// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Outcome of an atomic challenge verification and consume operation.</summary>
public sealed record ChallengeVerifyResult
{
    /// <summary>Gets whether the challenge was verified and atomically marked consumed.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Reason for failure when <see cref="Succeeded"/> is <see langword="false"/>.</summary>
    public ChallengeVerifyFailureReason? FailureReason { get; init; }

    /// <summary>The consumed challenge record when <see cref="Succeeded"/> is <see langword="true"/>.</summary>
    public ChallengeRecord? Challenge { get; init; }

    /// <summary>Remaining attempts after a failed secret or subject-stamp check, when known.</summary>
    public int? RemainingAttempts { get; init; }

    public static ChallengeVerifyResult Success(ChallengeRecord challenge) =>
        new() { Succeeded = true, Challenge = challenge };

    public static ChallengeVerifyResult Failure(ChallengeVerifyFailureReason reason, int? remainingAttempts = null) =>
        new()
        {
            Succeeded = false,
            FailureReason = reason,
            RemainingAttempts = remainingAttempts,
        };
}
