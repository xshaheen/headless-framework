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

    public async Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var confirmedAt = await store
            .TryConfirmEnlistedAsync(
                unitOfWork,
                subjectId,
                enrollmentId,
                matchedStep,
                recoveryCodeHashes,
                setupLifetime,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (confirmedAt.HasValue)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return confirmedAt;
    }

    public async Task<bool> TryAdvanceStepAsync(
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var advanced = await store
            .TryAdvanceStepEnlistedAsync(unitOfWork, subjectId, enrollmentId, step, cancellationToken)
            .ConfigureAwait(false);

        if (advanced)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return advanced;
    }

    public async Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeAsync(
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var consumed = await store
            .TryConsumeRecoveryCodeEnlistedAsync(unitOfWork, subjectId, codeHash, cancellationToken)
            .ConfigureAwait(false);

        if (consumed is not null)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return consumed;
    }

    public async Task<bool> ReplaceRecoveryCodesAsync(
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var replaced = await store
            .ReplaceRecoveryCodesEnlistedAsync(unitOfWork, subjectId, codeHashes, cancellationToken)
            .ConfigureAwait(false);

        if (replaced)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return replaced;
    }

    public async Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var disabled = await store.DisableEnlistedAsync(unitOfWork, subjectId, cancellationToken).ConfigureAwait(false);

        if (disabled)
        {
            UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
        }

        return disabled;
    }

    // Starting a setup and reading the status have no enlisted form, so unit.Totp exposes neither.
    public Task<TotpPendingUpsertResult> BeginOrReusePendingAsync(
        TotpStorePendingRequest request,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    ) => throw new UnreachableException();

    public Task<int> CountRecoveryCodesAsync(string subjectId, CancellationToken cancellationToken) =>
        throw new UnreachableException();
}
