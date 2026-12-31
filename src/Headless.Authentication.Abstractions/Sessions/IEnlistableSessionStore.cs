// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// Optional capability of an <see cref="ISessionStore" />: its writes can also run inside a caller's unit of work. A store that
/// does not implement it keeps working, and <c>unit.Sessions</c> refuses it.
/// </summary>
/// <remarks>
/// Each member does what its <see cref="ISessionStore" /> counterpart does, on the unit's own transaction: it opens no
/// connection, commits nothing, and retries nothing, so the unit's outcome alone decides whether the write happened.
/// The caller runs <see cref="ValidateEnlistment" /> first.
/// </remarks>
public interface IEnlistableSessionStore : ISessionStore
{
    /// <summary>Throws unless this store can write inside <paramref name="unitOfWork" />. Runs no command.</summary>
    /// <param name="unitOfWork">The active unit of work.</param>
    /// <exception cref="InvalidOperationException">
    /// The unit carries no transaction this store can write through, or runs on another database.
    /// </exception>
    void ValidateEnlistment(IUnitOfWork unitOfWork);

    /// <summary>Persists a new session inside the unit's transaction.</summary>
    Task<SessionStoreRecord> CreateEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreCreateRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reads a session as the unit's transaction sees it, the unit's own writes included, or <see langword="null" /> when it
    /// does not exist. Takes no lock that outlives the read.
    /// </summary>
    Task<SessionStoreRecord?> GetEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Returns whether the session last rotated within <paramref name="graceWindow" /> on the store clock. Returns
    /// <see langword="false" /> when it never rotated or does not exist. Takes no lock that outlives the read.
    /// </summary>
    /// <remarks>
    /// It lets a replayed token be recognized before the caller's guard locks rows of its own.
    /// <see cref="RotateEnlistedAsync" /> decides again under the session's lock.
    /// </remarks>
    Task<bool> IsWithinGraceWindowEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        TimeSpan graceWindow,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Rotates a session inside the unit's transaction, with the outcomes of <see cref="ISessionStore.RotateAsync" />.
    /// </summary>
    /// <remarks>
    /// The session stays locked until the unit ends, so no other rotation of it, enlisted or not, can succeed on the same
    /// generation meanwhile. A reuse revocation is written in the unit too; the caller applies it again when the unit
    /// rolls back.
    /// </remarks>
    Task<SessionStoreRotateResult> RotateEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreRotateRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Merges newly proved factors into an active session inside the unit's transaction. Returns <see langword="null" />
    /// and changes nothing when the session is absent, inactive, or its realm is not exactly
    /// <paramref name="requiredRealm" />, where <see langword="null" /> is the default realm.
    /// </summary>
    Task<SessionRecord?> RecordFactorProofsEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        string? requiredRealm,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Replaces the factor proofs of an active session inside the unit's transaction. Returns <see langword="null" /> and
    /// changes nothing when the session is absent or inactive.
    /// </summary>
    Task<SessionRecord?> ReplaceFactorProofsEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Updates scope or metadata on an active session inside the unit's transaction. Returns <see langword="null" />
    /// and changes nothing when the session is absent, inactive, or its realm is not exactly
    /// <paramref name="requiredRealm" />, where <see langword="null" /> is the default realm.
    /// </summary>
    /// <remarks>
    /// The store checks the realm, because only a read on the unit's own transaction sees a session the unit created.
    /// </remarks>
    Task<SessionRecord?> UpdateScopeEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreScopeUpdate update,
        string? requiredRealm,
        CancellationToken cancellationToken
    );

    /// <summary>Revokes a session and its descendant impersonation sessions inside the unit's transaction.</summary>
    Task<bool> RevokeEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Atomically revokes an active session chain and its active descendant impersonation sessions inside the unit's
    /// transaction, leaving already-expired sessions untouched. Returns the revoked session record, or
    /// <see langword="null"/> when the session does not exist, is already revoked, or is expired.
    /// </summary>
    Task<SessionRecord?> RevokeActiveEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Revokes a subject's active sessions, and their active descendant impersonation sessions, inside the unit's
    /// transaction, leaving already-expired sessions untouched. Returns the sessions that were active on the store
    /// clock when revoked, excluding already-revoked and expired sessions.
    /// </summary>
    Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        string? tenantId,
        string? accountId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    );
}
