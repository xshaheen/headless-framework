// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// The enlisted session surface behind <c>unit.Sessions</c>: every call runs inside the unit's own transaction, so the
/// unit's commit makes it durable and its rollback undoes it.
/// </summary>
/// <remarks>
/// A singleton registered by <c>AddHeadlessAuthentication</c>. It holds no unit: the caller's handle arrives per call,
/// and the call refuses a unit it cannot write inside before any command runs. Enlisted calls are never retried.
/// Application code reaches it through <c>unit.Sessions</c> rather than directly.
/// </remarks>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkSessions : IUnitOfWorkFeature
{
    /// <summary>Creates a session inside <paramref name="unitOfWork" />'s transaction and returns it with its refresh token.</summary>
    /// <remarks>
    /// No access token is minted, because a signed token stays valid even if the unit rolls back: mint one with
    /// <see cref="IAccessTokenIssuer" /> after the unit commits. <see cref="SessionIssueRequest.AccessTokenLifetime" /> and
    /// <see cref="SessionIssueRequest.AdditionalClaims" /> therefore have no effect here; pass them to the issuer.
    /// <see cref="ISessionLifecycleHook.OnIssuedAsync" /> runs after the commit, in a new service scope.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="request">The session to create.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The session and its refresh token.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<UnitOfWorkSessionIssued> IssueAsync(
        IUnitOfWork unitOfWork,
        SessionIssueRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>Updates the scope or metadata of an active session inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <remarks>
    /// No access token is minted, whatever <see cref="SessionScopeUpdateRequest.MintAccessToken" /> says: mint one with
    /// <see cref="IAccessTokenIssuer" /> after the unit commits. The call also sees a session issued earlier in the same unit.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="request">The scope and metadata changes.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The updated session, or <see langword="null" /> when it is absent, inactive, or in another realm.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<SessionRecord?> UpdateScopeAsync(
        IUnitOfWork unitOfWork,
        SessionScopeUpdateRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>Revokes one session and its descendant impersonation sessions inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <remarks>
    /// <see cref="ISessionLifecycleHook.OnRevokedAsync" /> runs after the commit, in a new service scope.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="sessionId">The session to revoke.</param>
    /// <param name="reason">Why the session ends.</param>
    /// <param name="revocationDetail">Optional audit detail.</param>
    /// <param name="revokedBySubjectId">The subject who revoked it, for audit.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns><see langword="true" /> when a session was revoked.</returns>
    /// <exception cref="ArgumentException">An argument is empty or invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<bool> RevokeAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Revokes every active session of a subject inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <remarks>
    /// A session that another transaction creates after this call is not revoked. When a credential change is the reason,
    /// also reject the old security stamp in an <see cref="ISessionRefreshValidator" />.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="subjectId">The subject.</param>
    /// <param name="tenantId">The tenant to match, or <see langword="null" /> for every tenant.</param>
    /// <param name="reason">Why the sessions end.</param>
    /// <param name="exceptSessionId">A session to keep.</param>
    /// <param name="accountId">The account to match, or <see langword="null" /> for every account.</param>
    /// <param name="revocationDetail">Optional audit detail.</param>
    /// <param name="revokedBySubjectId">The subject who revoked them, for audit.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>How many sessions were revoked, descendant impersonation sessions included.</returns>
    /// <exception cref="ArgumentException">An argument is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<int> RevokeAllForSubjectAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        string? tenantId,
        SessionRevocationReason reason,
        Guid? exceptSessionId,
        string? accountId,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken = default
    );
}
