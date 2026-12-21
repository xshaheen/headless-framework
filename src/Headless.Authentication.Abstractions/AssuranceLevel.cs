// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// NIST SP 800-63B / OIDC authenticator assurance levels carried on sessions, proofs, and step-up gates.
/// </summary>
[PublicAPI]
public enum AssuranceLevel
{
    /// <summary>No authenticator assurance established.</summary>
    None = 0,

    /// <summary>Single-factor authentication (password, email/SMS OTP, or magic link).</summary>
    Aal1 = 1,

    /// <summary>Multi-factor authentication (two distinct factors, or a user-verified synced passkey).</summary>
    Aal2 = 2,

    /// <summary>Hardware-backed, phishing-resistant multi-factor authentication (device-bound UV passkey).</summary>
    Aal3 = 3,
}
