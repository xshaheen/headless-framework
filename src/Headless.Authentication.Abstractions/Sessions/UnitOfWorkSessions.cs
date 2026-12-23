// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// One unit-of-work handle bound to authentication sessions, returned by <c>unit.Sessions</c>. Every call runs
/// inside that unit's transaction, so it takes effect only when the unit commits.
/// </summary>
/// <remarks>
/// Refresh, step-up, and impersonation have no counterpart here: <see cref="ISessionManager" /> always commits on its own,
/// so a reuse revocation holds when the unit rolls back.
/// One binding per unit, created on the first read of <c>unit.Sessions</c>; it owns nothing to dispose. The unit's
/// liveness is checked on each call, so a binding kept past the unit's completion throws on its next call.
/// </remarks>
[PublicAPI]
public sealed class UnitOfWorkSessions
{
    private readonly IUnitOfWorkSessions _sessions;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkSessions(IUnitOfWorkSessions sessions, IUnitOfWork unitOfWork)
    {
        _sessions = sessions;
        _unitOfWork = unitOfWork;
    }

    /// <summary>Creates a session inside the bound unit's transaction and returns it with its refresh token.</summary>
    /// <remarks>
    /// No access token is minted, because a signed token stays valid even if the unit rolls back: mint one with
    /// <see cref="IAccessTokenIssuer" /> after the unit commits. <see cref="SessionIssueRequest.AccessTokenLifetime" /> and
    /// <see cref="SessionIssueRequest.AdditionalClaims" /> therefore have no effect here; pass them to the issuer.
    /// <see cref="ISessionLifecycleHook.OnIssuedAsync" /> runs after the commit, in a new service scope.
    /// </remarks>
    /// <param name="request">The session to create.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The session and its refresh token.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<UnitOfWorkSessionIssued> IssueAsync(
        SessionIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return _sessions.IssueAsync(_unitOfWork, request, cancellationToken);
    }

    /// <summary>Updates the scope or metadata of an active session inside the bound unit's transaction.</summary>
    /// <remarks>
    /// No access token is minted, whatever <see cref="SessionScopeUpdateRequest.MintAccessToken" /> says: mint one with
    /// <see cref="IAccessTokenIssuer" /> after the unit commits. The call also sees a session issued earlier in the same unit.
    /// </remarks>
    /// <param name="request">The scope and metadata changes.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The updated session, or <see langword="null" /> when it is absent, inactive, or in another realm.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<SessionRecord?> UpdateScopeAsync(
        SessionScopeUpdateRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return _sessions.UpdateScopeAsync(_unitOfWork, request, cancellationToken);
    }

    /// <summary>Revokes one session and its descendant impersonation sessions inside the bound unit's transaction.</summary>
    /// <remarks>
    /// <see cref="ISessionLifecycleHook.OnRevokedAsync" /> runs after the commit, in a new service scope.
    /// </remarks>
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
    public Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    )
    {
        return _sessions.RevokeAsync(
            _unitOfWork,
            sessionId,
            reason,
            revocationDetail,
            revokedBySubjectId,
            cancellationToken
        );
    }

    /// <summary>Revokes every active session of a subject inside the bound unit's transaction.</summary>
    /// <remarks>
    /// A session that another transaction creates after this call is not revoked. When a credential change is the reason,
    /// also reject the old security stamp in an <see cref="ISessionRefreshValidator" />.
    /// </remarks>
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
    public Task<int> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId = null,
        SessionRevocationReason reason = SessionRevocationReason.AdminRevoked,
        Guid? exceptSessionId = null,
        string? accountId = null,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    )
    {
        return _sessions.RevokeAllForSubjectAsync(
            _unitOfWork,
            subjectId,
            tenantId,
            reason,
            exceptSessionId,
            accountId,
            revocationDetail,
            revokedBySubjectId,
            cancellationToken
        );
    }
}
