// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Single session-minting and lifecycle manager that every credential verifier feeds.
/// </summary>
public interface ISessionManager
{
    /// <summary>Mints a new session chain, access JWT, and HMAC-derived counter refresh token for a verified subject.</summary>
    Task<SessionIssued> IssueAsync(SessionIssueRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rotates a session using a refresh token. Runs registered <see cref="ISessionRefreshValidator"/> hooks before
    /// committing rotation, enforces DB-clock idle/absolute deadlines and grace-window policy, and revokes the entire
    /// chain on reuse outside the grace window.
    /// </summary>
    Task<SessionRefreshResult> RefreshAsync(
        SessionRefreshRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Records newly proved factor timestamps on an existing active session (step-up) and optionally mints a fresh
    /// access token reflecting the updated <c>amr</c>, <c>acr</c>, and <c>auth_time</c>.
    /// </summary>
    Task<SessionStepUpResult?> StepUpAsync(SessionStepUpRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the factor proofs on an active session (for example, dropping TOTP proof when a user disables 2FA).
    /// </summary>
    Task<SessionRecord?> ReplaceFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Updates tenant/account scope and/or session metadata on an active session chain while preserving
    /// <see cref="SessionRecord.AbsoluteExpiresAt"/> and <see cref="SessionRecord.FactorProofs"/>.
    /// </summary>
    Task<SessionScopeUpdateResult?> UpdateScopeAsync(
        SessionScopeUpdateRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reads a session by identifier without requiring an ambient tenant.</summary>
    Task<SessionRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>Reads an active session (and verifies any ancestor impersonator chain) in one store round-trip.</summary>
    Task<SessionRecord?> GetActiveAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>Checks whether a session (and its bound impersonator chain, if any) is active on the store clock.</summary>
    Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the subset of <paramref name="sessionIds"/> that are currently active (including active impersonator
    /// ancestor chains) on the store clock. Returns an empty set immediately when <paramref name="sessionIds"/> is empty.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetActiveIdsAsync(
        IReadOnlyCollection<Guid> sessionIds,
        CancellationToken cancellationToken = default
    );

    /// <summary>Revokes one session chain (and cascades to all descendant impersonation sessions bound to it).</summary>
    Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Parses and verifies <paramref name="refreshToken"/> against the configured session pepper key ring without
    /// rotating or triggering reuse detection, atomically revokes the target session chain (regardless of realm,
    /// matching <see cref="RevokeAsync"/>, and cascading to active descendant impersonation sessions) if active on the
    /// store clock, and fires <see cref="ISessionLifecycleHook.OnRevokedAsync"/> for the revoked target session.
    /// Returns the revoked session record, or <see langword="null"/> if the token is malformed, forged, unknown,
    /// already revoked, or expired.
    /// </summary>
    Task<SessionRecord?> RevokeByRefreshTokenAsync(
        string refreshToken,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Revokes all active sessions for a subject, optionally filtered by tenant/account and preserving one session,
    /// cascading to active descendant impersonation sessions while leaving already-expired sessions untouched. Returns
    /// the sessions that were active on the store clock when revoked (excluding already-revoked and expired sessions)
    /// and notifies <see cref="ISessionLifecycleHook.OnRevokedAsync"/> for each returned session.
    /// </summary>
    Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        SessionRevocationReason reason = SessionRevocationReason.AdminRevoked,
        Guid? exceptSessionId = null,
        string? accountId = null,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Lists active sessions for a subject (and optional tenant / account id), newest first.</summary>
    Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        string? accountId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Lists paginated sessions (active and optionally ended/revoked) for a subject, newest first.</summary>
    Task<SessionPage> ListForSubjectAsync(SessionListQuery query, CancellationToken cancellationToken = default);

    /// <summary>Purges expired and revoked sessions past retention in a bounded batch.</summary>
    Task<int> PurgeExpiredAsync(int batchSize = 500, CancellationToken cancellationToken = default);
}
