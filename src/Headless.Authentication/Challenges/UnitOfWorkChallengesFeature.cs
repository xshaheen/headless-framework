// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.UnitOfWork;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>Enlisted challenges: every refusal happens before the store runs a command, and nothing here retries.</summary>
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

        var record = await _Enlist(unitOfWork)
            .CreateEnlistedAsync(unitOfWork, create, cancellationToken)
            .ConfigureAwait(false);

        return ChallengeRequests.ToIssued(record, secret);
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

        return await _Enlist(unitOfWork)
            .RevokeByTargetEnlistedAsync(unitOfWork, purpose, target, tenantId, cancellationToken)
            .ConfigureAwait(false);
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

        return await _Enlist(unitOfWork)
            .RevokeBySubjectEnlistedAsync(unitOfWork, purpose, subjectId, tenantId, cancellationToken)
            .ConfigureAwait(false);
    }

    private IEnlistableChallengeStore _Enlist(IUnitOfWork unitOfWork)
    {
        UnitOfWorkEnlistment.RequireActive(unitOfWork, "authentication challenge");

        var enlistable =
            store as IEnlistableChallengeStore
            ?? throw UnitOfWorkEnlistment.StoreCannotEnlist(store, nameof(IEnlistableChallengeStore));

        enlistable.ValidateEnlistment(unitOfWork);
        UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);

        return enlistable;
    }
}
