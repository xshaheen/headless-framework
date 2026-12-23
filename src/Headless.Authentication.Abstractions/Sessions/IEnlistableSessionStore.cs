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
[PublicAPI]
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
    /// Revokes a subject's active sessions, and their descendant impersonation sessions, inside the unit's transaction.
    /// </summary>
    Task<int> RevokeAllForSubjectEnlistedAsync(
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
