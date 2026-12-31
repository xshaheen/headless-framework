// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>What an enlisted verification did, for the caller that has to count a failed attempt again.</summary>
public sealed record ChallengeStoreVerifyOutcome
{
    /// <summary>The verification result returned to the application.</summary>
    public required ChallengeVerifyResult Result { get; init; }

    /// <summary>
    /// The challenge whose attempt counter the call incremented without consuming it, or <see langword="null"/> when the
    /// call counted no failed attempt.
    /// </summary>
    public Guid? FailedAttemptChallengeId { get; init; }
}
