// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: store request/outcome envelopes paired with ISessionStore.

/// <summary>Store-level creation payload for a new session chain.</summary>
public sealed record SessionStoreCreateRequest
{
    public required Guid SessionId { get; init; }
    public string? TenantId { get; init; }
    public string? Realm { get; init; }
    public required string SubjectId { get; init; }
    public string? AccountId { get; init; }
    public string? AccountType { get; init; }
    public required SessionLifetimeClass LifetimeClass { get; init; }
    public bool AllowRefresh { get; init; } = true;
    public required ReadOnlyMemory<byte> SessionSalt { get; init; }
    public required string KeyId { get; init; }
    public required TimeSpan IdleLifetime { get; init; }
    public required TimeSpan AbsoluteLifetime { get; init; }

    /// <summary>
    /// Optional hard upper bound for <see cref="SessionRecord.AbsoluteExpiresAt"/> enforced directly against the store
    /// clock. When in the past on the store clock, creation fails.
    /// </summary>
    public DateTimeOffset? AbsoluteExpiresAtCap { get; init; }
    public required IReadOnlyList<AuthenticationMethodProof> FactorProofs { get; init; }
    public SessionImpersonation? Impersonation { get; init; }
    public SessionDeviceMetadata? DeviceMetadata { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Store-level CAS rotation payload evaluated on the store clock.</summary>
public sealed record SessionStoreRotateRequest
{
    public required Guid SessionId { get; init; }
    public required long PresentedGeneration { get; init; }
    public required TimeSpan IdleLifetime { get; init; }
    public required TimeSpan GraceWindow { get; init; }
    public required SessionGracePolicy GracePolicy { get; init; }

    /// <summary>
    /// Optional active pepper key identifier to re-key the session onto during generation rotation; when
    /// <see langword="null" />, preserves the session's existing key identifier. Grace-window reissues always preserve
    /// the stored key identifier.
    /// </summary>
    public string? ActiveKeyId { get; init; }

    /// <summary>
    /// The scope the caller decided on, or <see langword="null" /> to skip the check. When the locked session has another
    /// scope, a refresh that would succeed returns <see cref="SessionRefreshFailureReason.ConcurrentRefreshConflict" /> and
    /// changes nothing, because the decision was about another account. A replay still revokes the session.
    /// </summary>
    public SessionStoreExpectedScope? ExpectedScope { get; init; }

    public SessionDeviceMetadata? DeviceMetadata { get; init; }
    public IReadOnlyDictionary<string, string>? MetadataUpdates { get; init; }
}

/// <summary>The part of a session's scope that <see cref="ISessionManager.UpdateScopeAsync" /> can change.</summary>
public sealed record SessionStoreExpectedScope
{
    public required string? TenantId { get; init; }
    public required string? AccountId { get; init; }
    public required string? AccountType { get; init; }

    /// <summary>Returns whether <paramref name="session" /> still has this scope, compared ordinally.</summary>
    public bool Matches(SessionRecord session)
    {
        Argument.IsNotNull(session);

        return string.Equals(TenantId, session.TenantId, StringComparison.Ordinal)
            && string.Equals(AccountId, session.AccountId, StringComparison.Ordinal)
            && string.Equals(AccountType, session.AccountType, StringComparison.Ordinal);
    }
}

/// <summary>Outcome of a store-level CAS rotation.</summary>
public sealed record SessionStoreRotateResult
{
    public required bool Succeeded { get; init; }
    public SessionRefreshFailureReason? FailureReason { get; init; }
    public bool ReusedWithinGrace { get; init; }

    /// <summary>
    /// The updated session record on success, or the last known session record on failure (e.g., reuse detection or
    /// expiry) when the row existed, enabling security audit logging.
    /// </summary>
    public SessionStoreRecord? Record { get; init; }
}

/// <summary>Store-level payload for updating scope or metadata on an active session chain.</summary>
public sealed record SessionStoreScopeUpdate
{
    public required Guid SessionId { get; init; }
    public bool UpdateTenantId { get; init; }
    public string? TenantId { get; init; }
    public bool UpdateAccountId { get; init; }
    public string? AccountId { get; init; }
    public bool UpdateAccountType { get; init; }
    public string? AccountType { get; init; }
    public IReadOnlyDictionary<string, string>? MetadataUpdates { get; init; }
    public IReadOnlyList<string>? MetadataKeysToRemove { get; init; }
}

/// <summary>
/// Provider contract for durable single-row session chains. Implementations perform CAS generation rotation,
/// database-clock expiry and grace-window checks, multi-hop impersonation ancestor liveness, and reuse revocation
/// atomically.
/// </summary>
public interface ISessionStore
{
    /// <summary>Persists a new session chain row and computes its idle and absolute deadlines on the store clock.</summary>
    Task<SessionStoreRecord> CreateAsync(SessionStoreCreateRequest request, CancellationToken cancellationToken);

    /// <summary>Reads a session row (including salt and key id) by identifier without requiring an ambient tenant.</summary>
    Task<SessionStoreRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>
    /// Reads an active session in a single store round-trip, verifying liveness on the store clock for both the
    /// session and its entire impersonation ancestor chain. Returns <see langword="null"/> if absent or inactive.
    /// </summary>
    Task<SessionRecord?> GetActiveAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically rotates the session generation on CAS match, applies the grace policy for a generation-1 replay
    /// within the grace window, or revokes the entire chain (and bound descendants) on reuse outside the grace window,
    /// all judged on the store clock.
    /// </summary>
    Task<SessionStoreRotateResult> RotateAsync(SessionStoreRotateRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Checks whether a session is currently active (not revoked and within idle and absolute deadlines on the store
    /// clock). For an impersonation session, also requires every ancestor administrator chain to be active.
    /// </summary>
    Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the subset of <paramref name="sessionIds"/> that are currently active (not revoked and within idle and
    /// absolute deadlines on the store clock, with every ancestor administrator chain active for impersonation
    /// sessions). Returns an empty set immediately when <paramref name="sessionIds"/> is empty.
    /// </summary>
    Task<IReadOnlySet<Guid>> GetActiveIdsAsync(
        IReadOnlyCollection<Guid> sessionIds,
        CancellationToken cancellationToken
    );

    /// <summary>Merges newly proved factor timestamps into an active session row and returns the updated record.</summary>
    Task<SessionRecord?> RecordFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Replaces the entire factor-proof set on an active session row (e.g., removing MFA proof when 2FA is disabled).
    /// </summary>
    Task<SessionRecord?> ReplaceFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    );

    /// <summary>Updates tenant/account scope and/or metadata on an active session chain.</summary>
    Task<SessionRecord?> UpdateScopeAsync(SessionStoreScopeUpdate update, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes a session chain and cascades revocation (<see cref="SessionRevocationReason.ParentSessionRevoked"/>) to
    /// all active descendant impersonation sessions bound to it.
    /// </summary>
    Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Atomically revokes an active session chain (judged on the store clock, including any impersonator ancestor
    /// chain) and cascades revocation (<see cref="SessionRevocationReason.ParentSessionRevoked"/>) to active descendant
    /// impersonation sessions, leaving already-expired sessions untouched. Returns the revoked session record, or
    /// <see langword="null"/> when the session does not exist, is already revoked, or is expired.
    /// </summary>
    Task<SessionRecord?> RevokeActiveAsync(
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Revokes all active sessions for a subject (and optional tenant / account id), optionally preserving one session
    /// identifier, and cascades revocation with <see cref="SessionRevocationReason.ParentSessionRevoked"/> to active
    /// bound descendant impersonation sessions while leaving already-expired sessions untouched. Returns the sessions
    /// that were active on the store clock when revoked, excluding already-revoked and expired sessions.
    /// </summary>
    Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId,
        string? accountId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    );

    /// <summary>Lists active sessions for a subject (and optional tenant / account id), newest first.</summary>
    Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId,
        string? accountId,
        CancellationToken cancellationToken
    );

    /// <summary>Lists paginated sessions (active and optionally ended/revoked) for a subject, newest first.</summary>
    Task<SessionPage> ListForSubjectAsync(SessionListQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes sessions that expired or were revoked past <paramref name="retention"/> in a bounded batch using the
    /// store clock.
    /// </summary>
    Task<int> PurgeExpiredAsync(TimeSpan retention, int batchSize, CancellationToken cancellationToken);
}
