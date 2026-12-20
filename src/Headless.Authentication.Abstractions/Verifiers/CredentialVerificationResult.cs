// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Outcome of verifying a credential. Verifiers never mint sessions or tokens.</summary>
[PublicAPI]
public sealed record CredentialVerificationResult
{
    /// <summary>Gets whether credential verification succeeded.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Reason for failure when <see cref="Succeeded"/> is <see langword="false"/>.</summary>
    public CredentialVerificationFailureReason? FailureReason { get; init; }

    /// <summary>Verified subject and factor proofs when <see cref="Succeeded"/> is <see langword="true"/>.</summary>
    public VerifiedSubject? Subject { get; init; }

    /// <summary>Optional diagnostic detail suitable for callers or logs (never includes secrets).</summary>
    public string? ErrorDetail { get; init; }

    /// <summary>Optional retry delay when locked out or throttled.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Optional remaining attempts on an underlying challenge.</summary>
    public int? RemainingAttempts { get; init; }

    /// <summary>Optional challenge record consumed during verification.</summary>
    public ChallengeRecord? ConsumedChallenge { get; init; }

    public static CredentialVerificationResult Success(
        VerifiedSubject subject,
        ChallengeRecord? consumedChallenge = null
    ) =>
        new()
        {
            Succeeded = true,
            Subject = subject,
            ConsumedChallenge = consumedChallenge,
        };

    public static CredentialVerificationResult Failure(
        CredentialVerificationFailureReason reason,
        string? errorDetail = null,
        TimeSpan? retryAfter = null,
        int? remainingAttempts = null
    ) =>
        new()
        {
            Succeeded = false,
            FailureReason = reason,
            ErrorDetail = errorDetail,
            RetryAfter = retryAfter,
            RemainingAttempts = remainingAttempts,
        };
}
