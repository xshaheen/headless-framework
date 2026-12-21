// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>Reason a session refresh attempt failed.</summary>
[PublicAPI]
public enum SessionRefreshFailureReason
{
    /// <summary>No failure.</summary>
    None = 0,

    /// <summary>The refresh token was malformed or its HMAC signature did not verify.</summary>
    InvalidToken = 1,

    /// <summary>No session exists for the token's session identifier.</summary>
    NotFound = 2,

    /// <summary>The session was already revoked.</summary>
    Revoked = 3,

    /// <summary>The session passed its idle expiration deadline on the store clock.</summary>
    IdleExpired = 4,

    /// <summary>The session passed its absolute expiration deadline on the store clock.</summary>
    AbsoluteExpired = 5,

    /// <summary>A previously rotated refresh token was replayed outside the grace window; the entire chain was revoked.</summary>
    TokenReuseDetected = 6,

    /// <summary>
    /// A concurrent refresh arrived inside the grace window while <see cref="SessionGracePolicy.Conflict"/> is active;
    /// the session remains valid (maps to HTTP 409).
    /// </summary>
    ConcurrentRefreshConflict = 7,

    /// <summary>This impersonation session's bound administrator session chain is no longer active.</summary>
    ParentSessionInactive = 8,

    /// <summary>A registered <see cref="ISessionRefreshValidator"/> rejected the session before rotation.</summary>
    ValidationRejected = 9,

    /// <summary>This session does not permit refresh-token rotation (e.g., a non-refreshable impersonation session).</summary>
    RefreshNotAllowed = 10,
}
