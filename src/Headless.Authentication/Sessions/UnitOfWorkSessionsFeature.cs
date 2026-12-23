// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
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
    IServiceScopeFactory scopeFactory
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

        var stored = await _Enlist(unitOfWork)
            .CreateEnlistedAsync(unitOfWork, create, cancellationToken)
            .ConfigureAwait(false);

        _NotifyAfterCommit(unitOfWork, hook => hook.OnIssuedAsync(stored.Session, CancellationToken.None));

        return new UnitOfWorkSessionIssued
        {
            Session = stored.Session,
            RefreshToken = SessionRequests.CreateRefreshToken(keyRing, stored),
        };
    }

    public async Task<SessionRecord?> UpdateScopeAsync(
        IUnitOfWork unitOfWork,
        SessionScopeUpdateRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        var (update, realm) = SessionRequests.PrepareScopeUpdate(request);

        return await _Enlist(unitOfWork)
            .UpdateScopeEnlistedAsync(unitOfWork, update, realm, cancellationToken)
            .ConfigureAwait(false);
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

        var revoked = await _Enlist(unitOfWork)
            .RevokeEnlistedAsync(unitOfWork, sessionId, reason, revocationDetail, revokedBySubjectId, cancellationToken)
            .ConfigureAwait(false);

        if (revoked)
        {
            _NotifyAfterCommit(unitOfWork, hook =>
                hook.OnRevokedAsync(sessionId, reason, revocationDetail, CancellationToken.None)
            );
        }

        return revoked;
    }

    public async Task<int> RevokeAllForSubjectAsync(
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

        return await _Enlist(unitOfWork)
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
    }

    // The hooks are scoped services and this feature is a singleton, and the scope that made the call may be gone by
    // the time the unit commits, so they resolve from a scope of their own.
    private void _NotifyAfterCommit(IUnitOfWork unitOfWork, Func<ISessionLifecycleHook, Task> notify)
    {
        unitOfWork.OnCompleted(async () =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();

            foreach (var hook in scope.ServiceProvider.GetServices<ISessionLifecycleHook>())
            {
                await notify(hook).ConfigureAwait(false);
            }
        });
    }

    private IEnlistableSessionStore _Enlist(IUnitOfWork unitOfWork)
    {
        UnitOfWorkEnlistment.RequireActive(unitOfWork, "authentication session");

        var enlistable =
            store as IEnlistableSessionStore
            ?? throw UnitOfWorkEnlistment.StoreCannotEnlist(store, nameof(IEnlistableSessionStore));

        enlistable.ValidateEnlistment(unitOfWork);
        UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);

        return enlistable;
    }
}
