// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Reason a challenge verification attempt failed.</summary>
public enum ChallengeVerifyFailureReason
{
    /// <summary>No failure.</summary>
    None = 0,

    /// <summary>No challenge exists for the supplied identifier/target and purpose.</summary>
    NotFound = 1,

    /// <summary>The challenge has passed its expiry instant on the store clock.</summary>
    Expired = 2,

    /// <summary>The challenge was already consumed by an earlier verification.</summary>
    AlreadyConsumed = 3,

    /// <summary>The challenge reached its configured attempt cap.</summary>
    MaxAttemptsExceeded = 4,

    /// <summary>The supplied secret did not match the stored digest; the attempt counter was incremented.</summary>
    InvalidSecret = 5,

    /// <summary>The challenge was explicitly revoked or superseded before consumption.</summary>
    Revoked = 6,

    /// <summary>The challenge's stored target did not match the caller's expected target; the challenge was not consumed.</summary>
    TargetMismatch = 7,

    /// <summary>
    /// The secret matched, but the challenge is bound to a subject stamp and the caller's current stamp differs or was
    /// not supplied; the attempt counter was incremented and the challenge was not consumed.
    /// </summary>
    SubjectStampChanged = 8,
}
