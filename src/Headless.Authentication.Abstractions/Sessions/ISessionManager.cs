// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Single session-minting and lifecycle manager that every credential verifier feeds.
/// </summary>
[PublicAPI]
public interface ISessionManager
{
    /// <summary>Mints a new session chain, access JWT, and HMAC-derived counter refresh token for a verified subject.</summary>
    Task<SessionIssued> IssueAsync(SessionIssueRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rotates a session using a refresh token. Enforces DB-clock idle/absolute deadlines, grace window policy, and
    /// whole-chain revocation on reuse outside the grace window.
    /// </summary>
    Task<SessionRefreshResult> RefreshAsync(
        SessionRefreshRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Records newly proved factor timestamps on an existing active session (step-up) and mints a fresh access token
    /// reflecting the updated <c>amr</c>, <c>acr</c>, and <c>auth_time</c>.
    /// </summary>
    Task<SessionStepUpResult?> StepUpAsync(SessionStepUpRequest request, CancellationToken cancellationToken = default);

    /// <summary>Reads a session by identifier without requiring an ambient tenant.</summary>
    Task<SessionRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>Checks whether a session (and its bound impersonator chain, if any) is active on the store clock.</summary>
    Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>Revokes one session chain (and cascades to impersonation sessions bound to it).</summary>
    Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        CancellationToken cancellationToken = default
    );

    /// <summary>Revokes all active sessions for a subject, optionally keeping one session active.</summary>
    Task<int> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        SessionRevocationReason reason = SessionRevocationReason.AdminRevoked,
        Guid? exceptSessionId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Lists active sessions for a subject, newest first.</summary>
    Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Purges expired and long-revoked sessions in a bounded batch.</summary>
    Task<int> PurgeExpiredAsync(int batchSize = 500, CancellationToken cancellationToken = default);
}
