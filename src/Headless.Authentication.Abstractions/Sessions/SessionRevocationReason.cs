// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Reason a session chain was revoked.</summary>
[PublicAPI]
public enum SessionRevocationReason
{
    /// <summary>No revocation reason.</summary>
    None = 0,

    /// <summary>The user signed out explicitly.</summary>
    UserSignOut = 1,

    /// <summary>An administrator or automated security policy revoked the session.</summary>
    AdminRevoked = 2,

    /// <summary>A previously rotated refresh token was replayed outside the grace window.</summary>
    TokenReuse = 3,

    /// <summary>The subject's credentials or security stamp changed.</summary>
    SecurityStampChanged = 4,

    /// <summary>An impersonation session was stopped.</summary>
    ImpersonationEnded = 5,

    /// <summary>The parent administrator session bound to this impersonation chain was revoked.</summary>
    ParentSessionRevoked = 6,

    /// <summary>Revoked for an application-specific reason.</summary>
    Other = 7,
}
