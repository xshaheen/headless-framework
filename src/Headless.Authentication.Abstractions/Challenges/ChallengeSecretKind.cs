// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Kind of secret generated for a verification challenge.</summary>
[PublicAPI]
public enum ChallengeSecretKind
{
    /// <summary>Cryptographically random decimal digits (e.g., 6-digit OTP).</summary>
    NumericCode = 0,

    /// <summary>High-entropy URL-safe opaque token (e.g., magic link or invitation).</summary>
    OpaqueToken = 1,
}
