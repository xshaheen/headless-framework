// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// One unit-of-work handle bound to authentication sessions, returned by <c>unit.Sessions</c>. Every call runs
/// inside that unit's transaction, so it takes effect only when the unit commits.
/// </summary>
/// <remarks>
/// Impersonation has no counterpart here: <see cref="IImpersonationManager" /> always commits on its own.
/// One binding per unit, created on the first read of <c>unit.Sessions</c>; it owns nothing to dispose. The unit's
/// liveness is checked on each call, so a binding kept past the unit's completion throws on its next call.
/// </remarks>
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

    /// <summary>Refreshes a session inside the bound unit's transaction, after <paramref name="guard" /> allows it.</summary>
    /// <remarks>
    /// <para>
    /// The refresh verifies the token, runs the registered <see cref="ISessionRefreshValidator" /> services in a service
    /// scope of their own, runs <paramref name="guard" />, then locks the session, checks it again, and rotates it. Lock and
    /// check your own rows in the guard: they are locked before the session, and stay locked until the unit ends, so an
    /// account cannot be suspended between the check and the rotation. The guard runs only for a verified token of a session
    /// that is not revoked, and never for a replayed one. When another transaction changed the session's tenant, account, or
    /// account type meanwhile, the refresh returns <see cref="SessionRefreshFailureReason.ConcurrentRefreshConflict" />. A
    /// refusal leaves the refresh token usable, unless it asks to revoke the session; that revocation is part of the unit.
    /// </para>
    /// <para>
    /// A replayed token revokes the session in the unit, as such a refusal does. When the unit rolls back, a callback
    /// applies the revocation again on its own connection, so a block may return a failed result for either. A process that
    /// stops between the rollback and the callback loses it until the token is presented again. A block that replays after
    /// a refusal finds the session revoked, and returns <see cref="SessionRefreshFailureReason.Revoked" /> instead of the
    /// refusal.
    /// </para>
    /// <para>
    /// No access token is minted, because a signed token stays valid even if the unit rolls back: mint one with
    /// <see cref="IAccessTokenIssuer" /> after the unit commits. <see cref="SessionRefreshRequest.AccessTokenLifetime" /> and
    /// <see cref="SessionRefreshRequest.AdditionalClaims" /> therefore have no effect here; pass them to the issuer.
    /// <see cref="ISessionLifecycleHook.OnRotatedAsync" /> runs after the commit, and
    /// <see cref="ISessionLifecycleHook.OnReuseDetectedAsync" /> once the revocation is durable, both in a new service scope.
    /// </para>
    /// </remarks>
    /// <param name="request">The refresh token and what to update on the session.</param>
    /// <param name="guard">
    /// The application's own check, or <see langword="null" /> for none. The session it receives was read without a lock.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The outcome. A refusal is returned, not thrown, and leaves the unit active.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active or does not own its transaction, or the configured store cannot write inside it.
    /// </exception>
    public Task<UnitOfWorkSessionRefreshResult> RefreshAsync(
        SessionRefreshRequest request,
        Func<SessionRefreshValidationContext, CancellationToken, Task<SessionRefreshValidationResult>>? guard = null,
        CancellationToken cancellationToken = default
    )
    {
        return _sessions.RefreshAsync(_unitOfWork, request, guard, cancellationToken);
    }

    /// <summary>Records newly proved factors on an active session inside the bound unit's transaction.</summary>
    /// <remarks>
    /// No access token is minted, whatever <see cref="SessionStepUpRequest.MintAccessToken" /> says: mint one with
    /// <see cref="IAccessTokenIssuer" /> after the unit commits.
    /// </remarks>
    /// <param name="request">The session and its new proofs.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The updated session, or <see langword="null" /> when it is absent, inactive, or in another realm.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<SessionRecord?> StepUpAsync(SessionStepUpRequest request, CancellationToken cancellationToken = default)
    {
        return _sessions.StepUpAsync(_unitOfWork, request, cancellationToken);
    }

    /// <summary>
    /// Replaces the factor proofs of an active session inside the bound unit's transaction, for example when a factor is disabled in
    /// the same unit.
    /// </summary>
    /// <param name="sessionId">The session.</param>
    /// <param name="proofs">The proofs that remain; empty removes them all.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The updated session, or <see langword="null" /> when it is absent or inactive.</returns>
    /// <exception cref="ArgumentException">An argument is empty or invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<SessionRecord?> ReplaceFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken = default
    )
    {
        return _sessions.ReplaceFactorProofsAsync(_unitOfWork, sessionId, proofs, cancellationToken);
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

    /// <summary>
    /// Parses and verifies <paramref name="refreshToken" /> without rotating or triggering reuse detection, and revokes
    /// the session and its active descendant impersonation sessions inside the bound unit's transaction when active on
    /// the store clock.
    /// </summary>
    /// <remarks>
    /// <see cref="ISessionLifecycleHook.OnRevokedAsync" /> runs after the commit for the revoked target session (not
    /// separately for cascaded descendants), in a new service scope. Matches <see cref="RevokeAsync" /> in revoking
    /// regardless of realm while leaving already-expired sessions untouched.
    /// </remarks>
    /// <param name="refreshToken">The refresh token identifying the session to revoke.</param>
    /// <param name="reason">Why the session ends.</param>
    /// <param name="revocationDetail">Optional audit detail.</param>
    /// <param name="revokedBySubjectId">The subject who revoked it, for audit.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>
    /// The revoked active session, or <see langword="null" /> when the token is malformed, forged, unknown, already
    /// revoked, or expired.
    /// </returns>
    /// <exception cref="ArgumentException">Revocation metadata is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<SessionRecord?> RevokeByRefreshTokenAsync(
        string refreshToken,
        SessionRevocationReason reason = SessionRevocationReason.UserSignOut,
        string? revocationDetail = null,
        string? revokedBySubjectId = null,
        CancellationToken cancellationToken = default
    )
    {
        return _sessions.RevokeByRefreshTokenAsync(
            _unitOfWork,
            refreshToken,
            reason,
            revocationDetail,
            revokedBySubjectId,
            cancellationToken
        );
    }

    /// <summary>Revokes every active session of a subject inside the bound unit's transaction, leaving already-expired sessions untouched.</summary>
    /// <remarks>
    /// A session that another transaction creates after this call is not revoked. When a credential change is the reason,
    /// also reject the old security stamp in an <see cref="ISessionRefreshValidator" />.
    /// <see cref="ISessionLifecycleHook.OnRevokedAsync" /> runs after the commit for each returned active session, in a
    /// new service scope.
    /// </remarks>
    /// <param name="subjectId">The subject.</param>
    /// <param name="tenantId">The tenant to match, or <see langword="null" /> for every tenant.</param>
    /// <param name="reason">Why the sessions end.</param>
    /// <param name="exceptSessionId">A session to keep.</param>
    /// <param name="accountId">The account to match, or <see langword="null" /> for every account.</param>
    /// <param name="revocationDetail">Optional audit detail.</param>
    /// <param name="revokedBySubjectId">The subject who revoked them, for audit.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>
    /// Every session that was active on the store clock when revoked, active descendant impersonation sessions
    /// included, excluding already-revoked and expired sessions.
    /// </returns>
    /// <exception cref="ArgumentException">An argument is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectAsync(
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
