// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.UnitOfWork;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>
/// Enlisted challenges: every refusal happens before the store runs a command, and nothing here retries. The one write
/// outside the unit is the recount of a failed attempt after the unit failed.
/// </summary>
internal sealed class UnitOfWorkChallengesFeature(
    IChallengeStore store,
    IGuidGenerator guidGenerator,
    IOptionsMonitor<ChallengeOptions> optionsMonitor
) : IUnitOfWorkChallenges
{
    public async Task<ChallengeIssued> IssueAsync(
        IUnitOfWork unitOfWork,
        ChallengeIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(request);
        var (create, secret) = ChallengeRequests.PrepareIssue(request, optionsMonitor.CurrentValue, guidGenerator);
        cancellationToken.ThrowIfCancellationRequested();

        var record = await _Enlist(unitOfWork)
            .CreateEnlistedAsync(unitOfWork, create, cancellationToken)
            .ConfigureAwait(false);

        UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);

        return ChallengeRequests.ToIssued(record, secret);
    }

    public async Task<ChallengeVerifyResult> VerifyAsync(
        IUnitOfWork unitOfWork,
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        var verify = ChallengeRequests.PrepareVerify(request, optionsMonitor.CurrentValue);
        var enlisted = _Enlist(unitOfWork);
        cancellationToken.ThrowIfCancellationRequested();

        if (verify is null)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret);
        }

        var outcome = await enlisted
            .VerifyAndConsumeEnlistedAsync(unitOfWork, verify, cancellationToken)
            .ConfigureAwait(false);

        return _Settle(unitOfWork, enlisted, outcome);
    }

    public Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        IUnitOfWork unitOfWork,
        ChallengeVerifyOpaqueTokenRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);

        if (ChallengeRequests.TryParseOpaqueToken(request, out var parsed))
        {
            return VerifyAsync(unitOfWork, parsed, cancellationToken);
        }

        // Refused like a well-formed token would be on a unit it cannot join, so a caller never mistakes one for the other.
        _Enlist(unitOfWork);

        return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
    }

    public async Task<ChallengeVerifyResult> VerifyByTargetAsync(
        IUnitOfWork unitOfWork,
        ChallengeVerifyByTargetRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        var verify = ChallengeRequests.PrepareVerifyByTarget(request, optionsMonitor.CurrentValue);
        var enlisted = _Enlist(unitOfWork);
        cancellationToken.ThrowIfCancellationRequested();

        if (verify is null)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret);
        }

        var outcome = await enlisted
            .VerifyAndConsumeByTargetEnlistedAsync(unitOfWork, verify, cancellationToken)
            .ConfigureAwait(false);

        return _Settle(unitOfWork, enlisted, outcome);
    }

    public async Task<int> RevokeByTargetAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        ChallengeRequests.ValidateRevokeByTarget(purpose, target, tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        var revokedCount = await _Enlist(unitOfWork)
            .RevokeByTargetEnlistedAsync(unitOfWork, purpose, target, tenantId, cancellationToken)
            .ConfigureAwait(false);

        if (revokedCount > 0)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return revokedCount;
    }

    public async Task<int> RevokeBySubjectAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        ChallengeRequests.ValidateRevokeBySubject(purpose, subjectId, tenantId);
        cancellationToken.ThrowIfCancellationRequested();

        var revokedCount = await _Enlist(unitOfWork)
            .RevokeBySubjectEnlistedAsync(unitOfWork, purpose, subjectId, tenantId, cancellationToken)
            .ConfigureAwait(false);

        if (revokedCount > 0)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return revokedCount;
    }

    public async Task<int> DeleteForSubjectsAsync(
        IUnitOfWork unitOfWork,
        ChallengeDeleteRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        ChallengeRequests.ValidateDeleteRequest(request);
        cancellationToken.ThrowIfCancellationRequested();

        var deletedCount = await _Enlist(unitOfWork)
            .DeleteForSubjectsEnlistedAsync(unitOfWork, request, cancellationToken)
            .ConfigureAwait(false);

        if (deletedCount > 0)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return deletedCount;
    }

    private static ChallengeVerifyResult _Settle(
        IUnitOfWork unitOfWork,
        IEnlistableChallengeStore enlisted,
        ChallengeStoreVerifyOutcome outcome
    )
    {
        if (outcome.Result.Succeeded || outcome.FailedAttemptChallengeId is not null)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        if (outcome.FailedAttemptChallengeId is { } challengeId)
        {
            // A caller answers a wrong code with an error, and a block that returns one rolls back. Refunding the attempt
            // then would give a guesser unlimited tries, so the failure counts it again on the store's own connection.
            unitOfWork.OnFailed(failure => _CountAgainAsync(enlisted, challengeId, failure.Reason));
        }

        return outcome.Result;
    }

    private static async ValueTask _CountAgainAsync(
        IEnlistableChallengeStore enlisted,
        Guid challengeId,
        UnitOfWorkFailureReason failure
    )
    {
        if (failure == UnitOfWorkFailureReason.Rehearsed)
        {
            // The block runs again with the same secret and counts the attempt itself.
            return;
        }

        await enlisted.CountFailedAttemptAsync(challengeId, CancellationToken.None).ConfigureAwait(false);
    }

    private IEnlistableChallengeStore _Enlist(IUnitOfWork unitOfWork)
    {
        UnitOfWorkEnlistment.RequireActive(unitOfWork, "authentication challenge");

        var enlistable =
            store as IEnlistableChallengeStore
            ?? throw UnitOfWorkEnlistment.StoreCannotEnlist(store, nameof(IEnlistableChallengeStore));

        enlistable.ValidateEnlistment(unitOfWork);

        return enlistable;
    }
}
