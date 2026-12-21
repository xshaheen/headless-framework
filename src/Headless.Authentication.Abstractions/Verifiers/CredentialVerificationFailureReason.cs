// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Reason a credential verification failed.</summary>
[PublicAPI]
public enum CredentialVerificationFailureReason
{
    /// <summary>No failure.</summary>
    None = 0,

    /// <summary>The supplied credentials were invalid or the account was not found.</summary>
    InvalidCredentials = 1,

    /// <summary>The account is temporarily locked out.</summary>
    LockedOut = 2,

    /// <summary>The account is not allowed to sign in (e.g., unconfirmed email or disabled).</summary>
    NotAllowed = 3,

    /// <summary>The underlying challenge or credential has expired.</summary>
    Expired = 4,

    /// <summary>The underlying challenge reached its maximum verification attempts.</summary>
    ChallengeExhausted = 5,

    /// <summary>A replay of an already-used credential or time step was detected.</summary>
    ReplayDetected = 6,

    /// <summary>An upstream verifier or identity store was unavailable.</summary>
    Unavailable = 7,
}
