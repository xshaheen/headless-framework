// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Authentication.Internal;
using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// An <see cref="ITotpStore" /> bound to one unit of work, so <see cref="TotpService" /> and the credential verifiers run the same
/// checks on the unit's transaction as they do on their own. A write stops the replay of an observed unit; a call that
/// fails validation or only reads leaves the unit replayable.
/// </summary>
internal sealed class EnlistedTotpStore(IEnlistableTotpStore store, IUnitOfWork unitOfWork) : ITotpStore
{
    public Task<TotpAuthenticatorStoreRecord?> GetAsync(string subjectId, CancellationToken cancellationToken) =>
        store.GetEnlistedAsync(unitOfWork, subjectId, cancellationToken);

    public Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    ) =>
        _Writer()
            .TryConfirmEnlistedAsync(
                unitOfWork,
                subjectId,
                enrollmentId,
                matchedStep,
                recoveryCodeHashes,
                setupLifetime,
                cancellationToken
            );

    public Task<bool> TryAdvanceStepAsync(
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken cancellationToken
    ) => _Writer().TryAdvanceStepEnlistedAsync(unitOfWork, subjectId, enrollmentId, step, cancellationToken);

    public Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeAsync(
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    ) => _Writer().TryConsumeRecoveryCodeEnlistedAsync(unitOfWork, subjectId, codeHash, cancellationToken);

    public Task<bool> ReplaceRecoveryCodesAsync(
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    ) => _Writer().ReplaceRecoveryCodesEnlistedAsync(unitOfWork, subjectId, codeHashes, cancellationToken);

    public Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken) =>
        _Writer().DisableEnlistedAsync(unitOfWork, subjectId, cancellationToken);

    // Starting a setup and reading the status have no enlisted form, so unit.Totp exposes neither.
    public Task<TotpPendingUpsertResult> BeginOrReusePendingAsync(
        TotpStorePendingRequest request,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    ) => throw new UnreachableException();

    public Task<int> CountRecoveryCodesAsync(string subjectId, CancellationToken cancellationToken) =>
        throw new UnreachableException();

    private IEnlistableTotpStore _Writer()
    {
        UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);

        return store;
    }
}
