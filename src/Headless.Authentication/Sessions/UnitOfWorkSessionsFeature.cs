// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>
/// Enlisted sessions: every refusal happens before the store runs a command, and nothing here retries. No access token
/// is minted, because a signed token cannot be rolled back.
/// </summary>
internal sealed class UnitOfWorkSessionsFeature(
    ISessionStore store,
    IGuidGenerator guidGenerator,
    IOptionsMonitor<SessionOptions> optionsMonitor,
    IServiceScopeFactory scopeFactory,
    ILogger<UnitOfWorkSessionsFeature> logger
) : IUnitOfWorkSessions
{
    public async Task<UnitOfWorkSessionIssued> IssueAsync(
        IUnitOfWork unitOfWork,
        SessionIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(request);
        var (create, keyRing) = SessionRequests.PrepareIssue(request, optionsMonitor.CurrentValue, guidGenerator);
        cancellationToken.ThrowIfCancellationRequested();

        var stored = await _Enlist(unitOfWork)
            .CreateEnlistedAsync(unitOfWork, create, cancellationToken)
            .ConfigureAwait(false);

        UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        _NotifyAfterCommit(unitOfWork, nameof(ISessionLifecycleHook.OnIssuedAsync), stored.Session.SessionId, hook =>
            hook.OnIssuedAsync(stored.Session, CancellationToken.None)
        );

        return new UnitOfWorkSessionIssued
        {
            Session = stored.Session,
            RefreshToken = SessionRequests.CreateRefreshToken(keyRing, stored),
        };
    }

    public async Task<UnitOfWorkSessionRefreshResult> RefreshAsync(
        IUnitOfWork unitOfWork,
        SessionRefreshRequest request,
        Func<SessionRefreshValidationContext, CancellationToken, Task<SessionRefreshValidationResult>>? guard,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(request);
        var requestedRealm = SessionRequests.NormalizeRealm(request.Realm, nameof(request.Realm));

        if (unitOfWork.Resource is { IsOwned: false })
        {
            // A replay must stay revoked when the unit fails. Only an owned unit has released the session by then: here
            // the caller's transaction would still hold it, and the revocation would wait for it and be lost.
            throw new InvalidOperationException(
                "A session refresh needs a unit of work that owns its transaction. Open the unit with RunAsync instead of enlisting a transaction you commit yourself, or call ISessionManager.RefreshAsync, which commits on its own."
            );
        }

        var enlisted = _Enlist(unitOfWork);

        if (!RefreshTokenProtector.TryParse(request.RefreshToken, out var parsed))
        {
            return _Refuse(SessionRefreshFailureReason.InvalidToken);
        }

        // Read without a lock: the guard locks the application's rows first, and the rotation checks again under the
        // session's lock.
        var existing = await enlisted
            .GetEnlistedAsync(unitOfWork, parsed.SessionId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return _Refuse(SessionRefreshFailureReason.NotFound);
        }

        var options = optionsMonitor.CurrentValue;
        var keyRing = SessionRequests.CreateKeyRing(options);

        if (SessionRequests.CheckRefresh(requestedRealm, keyRing, existing, in parsed) is { } refusal)
        {
            // An unverified caller learns nothing about the session it named.
            return _Refuse(refusal, refusal == SessionRefreshFailureReason.RefreshNotAllowed ? existing.Session : null);
        }

        var rotate = SessionRequests.PrepareRotate(request, options, existing.Session, parsed.Generation);

        if (
            !existing.Session.IsRevoked
            && !await _IsReplayAsync(enlisted, unitOfWork, rotate, existing.Session, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            var context = new SessionRefreshValidationContext { Session = existing.Session, Request = request };
            var decision = await _DecideAsync(context, guard, cancellationToken).ConfigureAwait(false);

            if (!decision.Allowed)
            {
                if (decision.RevokeSession)
                {
                    await RevokeAsync(
                            unitOfWork,
                            existing.Session.SessionId,
                            decision.RevocationReason,
                            decision.Detail,
                            revokedBySubjectId: null,
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    // The caller answers this refusal with an error, and a block that returns one rolls back. The
                    // decision to end the session stands without the unit's writes, as it does for a replayed token.
                    unitOfWork.OnFailed(failure =>
                        _ReapplyRefusalRevocationAsync(existing.Session.SessionId, decision, failure.Reason)
                    );
                }

                return _Refuse(
                    SessionRefreshFailureReason.ValidationRejected,
                    existing.Session,
                    rejectionDetail: decision.Detail
                );
            }
        }

        var rotated = await enlisted.RotateEnlistedAsync(unitOfWork, rotate, cancellationToken).ConfigureAwait(false);

        if (!rotated.Succeeded || rotated.Record is null)
        {
            var session = rotated.Record?.Session ?? existing.Session;

            if (rotated.FailureReason == SessionRefreshFailureReason.TokenReuseDetected)
            {
                logger.LogRefreshTokenReuseDetected(session.SessionId);
                _NotifyAfterCommit(
                    unitOfWork,
                    nameof(ISessionLifecycleHook.OnReuseDetectedAsync),
                    session.SessionId,
                    hook => hook.OnReuseDetectedAsync(session, CancellationToken.None)
                );
                unitOfWork.OnFailed(failure => _ReapplyReuseRevocationAsync(session, rotate, failure.Reason));
            }

            return _Refuse(rotated.FailureReason ?? SessionRefreshFailureReason.InvalidToken, session);
        }

        var refreshed = rotated.Record.Session;
        _NotifyAfterCommit(unitOfWork, nameof(ISessionLifecycleHook.OnRotatedAsync), refreshed.SessionId, hook =>
            hook.OnRotatedAsync(refreshed, rotated.ReusedWithinGrace, CancellationToken.None)
        );

        return new UnitOfWorkSessionRefreshResult
        {
            Succeeded = true,
            ReusedWithinGrace = rotated.ReusedWithinGrace,
            Session = refreshed,
            RefreshToken = SessionRequests.CreateRefreshToken(keyRing, rotated.Record),
        };
    }

    public async Task<SessionRecord?> StepUpAsync(
        IUnitOfWork unitOfWork,
        SessionStepUpRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(request);
        Argument.IsNotEmpty(request.SessionId);
        Argument.IsNotNullOrEmpty(request.Proofs);
        var realm = SessionRequests.NormalizeRealm(request.Realm, nameof(request.Realm));
        cancellationToken.ThrowIfCancellationRequested();

        var updated = await _Enlist(unitOfWork)
            .RecordFactorProofsEnlistedAsync(
                unitOfWork,
                request.SessionId,
                // Copied, because an in-memory unit applies the proofs at commit and the caller may have changed its
                // list by then.
                [.. request.Proofs],
                realm,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (updated is not null)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return updated;
    }

    public async Task<SessionRecord?> ReplaceFactorProofsAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotEmpty(sessionId);
        Argument.IsNotNull(proofs);
        cancellationToken.ThrowIfCancellationRequested();

        var updated = await _Enlist(unitOfWork)
            .ReplaceFactorProofsEnlistedAsync(unitOfWork, sessionId, [.. proofs], cancellationToken)
            .ConfigureAwait(false);

        if (updated is not null)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return updated;
    }

    public async Task<SessionRecord?> UpdateScopeAsync(
        IUnitOfWork unitOfWork,
        SessionScopeUpdateRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        var (update, realm) = SessionRequests.PrepareScopeUpdate(request);
        cancellationToken.ThrowIfCancellationRequested();

        var updated = await _Enlist(unitOfWork)
            .UpdateScopeEnlistedAsync(unitOfWork, update, realm, cancellationToken)
            .ConfigureAwait(false);

        if (updated is not null)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return updated;
    }

    public async Task<bool> RevokeAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        SessionRequests.ValidateRevoke(sessionId, revocationDetail, revokedBySubjectId);
        cancellationToken.ThrowIfCancellationRequested();

        var revoked = await _Enlist(unitOfWork)
            .RevokeEnlistedAsync(unitOfWork, sessionId, reason, revocationDetail, revokedBySubjectId, cancellationToken)
            .ConfigureAwait(false);

        if (revoked)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
            _NotifyAfterCommit(unitOfWork, nameof(ISessionLifecycleHook.OnRevokedAsync), sessionId, hook =>
                hook.OnRevokedAsync(sessionId, reason, revocationDetail, CancellationToken.None)
            );
        }

        return revoked;
    }

    public async Task<SessionRecord?> RevokeByRefreshTokenAsync(
        IUnitOfWork unitOfWork,
        string refreshToken,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        SessionRequests.ValidateRevocationMetadata(revocationDetail, revokedBySubjectId);
        cancellationToken.ThrowIfCancellationRequested();

        var enlisted = _Enlist(unitOfWork);

        if (!RefreshTokenProtector.TryParse(refreshToken, out var parsed))
        {
            return null;
        }

        var existing = await enlisted
            .GetEnlistedAsync(unitOfWork, parsed.SessionId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            return null;
        }

        var keyRing = SessionRequests.CreateKeyRing(optionsMonitor.CurrentValue);

        if (!SessionRequests.VerifyRefreshTokenForRevocation(keyRing, existing, in parsed))
        {
            return null;
        }

        var revoked = await enlisted
            .RevokeActiveEnlistedAsync(
                unitOfWork,
                parsed.SessionId,
                reason,
                revocationDetail,
                revokedBySubjectId,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (revoked is not null)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
            _NotifyAfterCommit(unitOfWork, nameof(ISessionLifecycleHook.OnRevokedAsync), revoked.SessionId, hook =>
                hook.OnRevokedAsync(revoked.SessionId, reason, revocationDetail, CancellationToken.None)
            );
        }

        return revoked;
    }

    public async Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        string? tenantId,
        SessionRevocationReason reason,
        Guid? exceptSessionId,
        string? accountId,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        SessionRequests.ValidateRevokeAll(subjectId, tenantId, accountId, revocationDetail, revokedBySubjectId);
        cancellationToken.ThrowIfCancellationRequested();

        var revoked = await _Enlist(unitOfWork)
            .RevokeAllForSubjectEnlistedAsync(
                unitOfWork,
                subjectId,
                tenantId,
                accountId,
                reason,
                revocationDetail,
                revokedBySubjectId,
                exceptSessionId,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (revoked.Count > 0)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
            unitOfWork.OnCompleted(() => _NotifyBulkRevokedAsync(revoked, reason));
        }

        return revoked;
    }

    private static UnitOfWorkSessionRefreshResult _Refuse(
        SessionRefreshFailureReason reason,
        SessionRecord? session = null,
        string? rejectionDetail = null
    ) =>
        new()
        {
            Succeeded = false,
            FailureReason = reason,
            Session = session,
            RejectionDetail = rejectionDetail,
        };

    // Decided before the guard, so a guard that refuses the account cannot hide a stolen token. Generations and the time
    // since the last rotation only grow, so a replay found here is still one when the rotation locks the session.
    private static async Task<bool> _IsReplayAsync(
        IEnlistableSessionStore enlisted,
        IUnitOfWork unitOfWork,
        SessionStoreRotateRequest rotate,
        SessionRecord session,
        CancellationToken cancellationToken
    )
    {
        if (rotate.PresentedGeneration >= session.Generation)
        {
            return false;
        }

        if (rotate.PresentedGeneration < session.Generation - 1 || rotate.GraceWindow <= TimeSpan.Zero)
        {
            return true;
        }

        return !await enlisted
            .IsWithinGraceWindowEnlistedAsync(unitOfWork, session.SessionId, rotate.GraceWindow, cancellationToken)
            .ConfigureAwait(false);
    }

    // The registered validators run first, before the guard locks any row they might read on another connection.
    private async Task<SessionRefreshValidationResult> _DecideAsync(
        SessionRefreshValidationContext context,
        Func<SessionRefreshValidationContext, CancellationToken, Task<SessionRefreshValidationResult>>? guard,
        CancellationToken cancellationToken
    )
    {
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            foreach (var validator in scope.ServiceProvider.GetServices<ISessionRefreshValidator>())
            {
                var decision = await validator.ValidateAsync(context, cancellationToken).ConfigureAwait(false);

                if (!decision.Allowed)
                {
                    return decision;
                }
            }
        }

        return guard is null
            ? SessionRefreshValidationResult.Allow()
            : await guard(context, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask _ReapplyReuseRevocationAsync(
        SessionRecord session,
        SessionStoreRotateRequest rotate,
        UnitOfWorkFailureReason failure
    )
    {
        if (failure == UnitOfWorkFailureReason.Rehearsed)
        {
            // The block runs again and meets the same token. Ending the session now would change what it finds.
            return;
        }

        // The unit may have rolled back the very rotation that made this token old; then nothing was replayed.
        var committed = await store.GetAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false);

        if (committed is null || rotate.PresentedGeneration >= committed.Session.Generation)
        {
            return;
        }

        // Decided again on the committed session, where the token may still be within its grace window. Generations only
        // grow, so this call can revoke the session but never rotate it.
        var replayed = await store
            .RotateAsync(rotate with { GracePolicy = SessionGracePolicy.Conflict }, CancellationToken.None)
            .ConfigureAwait(false);

        // A commit reported as failed can still have landed. The session is then already revoked for this replay, and the
        // hook that waits for a completed unit never ran.
        var landed =
            failure == UnitOfWorkFailureReason.InDoubt
            && replayed.FailureReason == SessionRefreshFailureReason.Revoked
            && replayed.Record?.Session.RevocationReason == SessionRevocationReason.TokenReuse;

        if (landed || replayed.FailureReason == SessionRefreshFailureReason.TokenReuseDetected)
        {
            await _NotifyAsync(nameof(ISessionLifecycleHook.OnReuseDetectedAsync), session.SessionId, hook =>
                    hook.OnReuseDetectedAsync(session, CancellationToken.None)
                )
                .ConfigureAwait(false);
        }
    }

    private async ValueTask _ReapplyRefusalRevocationAsync(
        Guid sessionId,
        SessionRefreshValidationResult decision,
        UnitOfWorkFailureReason failure
    )
    {
        if (failure == UnitOfWorkFailureReason.Rehearsed)
        {
            // The block runs again and refuses the session itself.
            return;
        }

        var revoked = await store
            .RevokeAsync(
                sessionId,
                decision.RevocationReason,
                decision.Detail,
                revokedBySubjectId: null,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        if (!revoked && failure == UnitOfWorkFailureReason.InDoubt)
        {
            // A commit reported as failed can still have landed. The session is then already revoked for this refusal,
            // and the hook that waits for a completed unit never ran.
            var committed = await store.GetAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            revoked =
                committed?.Session is { IsRevoked: true } session
                && session.RevocationReason == decision.RevocationReason
                && string.Equals(session.RevocationDetail, decision.Detail, StringComparison.Ordinal);
        }

        if (revoked)
        {
            await _NotifyAsync(nameof(ISessionLifecycleHook.OnRevokedAsync), sessionId, hook =>
                    hook.OnRevokedAsync(sessionId, decision.RevocationReason, decision.Detail, CancellationToken.None)
                )
                .ConfigureAwait(false);
        }
    }

    // The hooks are scoped services and this feature is a singleton, and the scope that made the call may be gone by
    // the time the unit commits, so they resolve from a scope of their own.
    private void _NotifyAfterCommit(
        IUnitOfWork unitOfWork,
        string eventName,
        Guid sessionId,
        Func<ISessionLifecycleHook, Task> notify
    )
    {
        unitOfWork.OnCompleted(() => _NotifyAsync(eventName, sessionId, notify));
    }

    private async ValueTask _NotifyAsync(string eventName, Guid sessionId, Func<ISessionLifecycleHook, Task> notify)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await SessionRequests
            .NotifyLifecycleHooksAsync(
                scope.ServiceProvider.GetServices<ISessionLifecycleHook>(),
                logger,
                eventName,
                sessionId,
                notify
            )
            .ConfigureAwait(false);
    }

    private async ValueTask _NotifyBulkRevokedAsync(
        IReadOnlyList<SessionRecord> revoked,
        SessionRevocationReason fallbackReason
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var hooks = scope.ServiceProvider.GetServices<ISessionLifecycleHook>().ToArray();

        if (hooks.Length == 0)
        {
            return;
        }

        foreach (var session in revoked)
        {
            var effectiveReason = session.RevocationReason ?? fallbackReason;
            await SessionRequests
                .NotifyLifecycleHooksAsync(
                    hooks,
                    logger,
                    nameof(ISessionLifecycleHook.OnRevokedAsync),
                    session.SessionId,
                    hook =>
                        hook.OnRevokedAsync(
                            session.SessionId,
                            effectiveReason,
                            session.RevocationDetail,
                            CancellationToken.None
                        )
                )
                .ConfigureAwait(false);
        }
    }

    private IEnlistableSessionStore _Enlist(IUnitOfWork unitOfWork)
    {
        UnitOfWorkEnlistment.RequireActive(unitOfWork, "authentication session");

        var enlistable =
            store as IEnlistableSessionStore
            ?? throw UnitOfWorkEnlistment.StoreCannotEnlist(store, nameof(IEnlistableSessionStore));

        enlistable.ValidateEnlistment(unitOfWork);

        return enlistable;
    }
}
