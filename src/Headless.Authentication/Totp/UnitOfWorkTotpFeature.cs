// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.Encryption;
using Headless.UnitOfWork;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

/// <summary>
/// Enlisted TOTP: every refusal happens before the store runs a command, and nothing here retries. The checks are the
/// ones <see cref="TotpService" /> and the credential verifiers run, on a store bound to the unit.
/// </summary>
internal sealed class UnitOfWorkTotpFeature(
    ITotpStore store,
    IFieldEncryptor fieldEncryptor,
    IGuidGenerator guidGenerator,
    TimeProvider timeProvider,
    IOptionsMonitor<TotpOptions> optionsMonitor
) : IUnitOfWorkTotp
{
    public async Task<TotpConfirmResult> ConfirmSetupAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        string code,
        CancellationToken cancellationToken = default
    )
    {
        return await _Service(unitOfWork).ConfirmSetupAsync(subjectId, code, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        CancellationToken cancellationToken = default
    )
    {
        return await _Service(unitOfWork)
            .RegenerateRecoveryCodesAsync(subjectId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> DisableAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        CancellationToken cancellationToken = default
    )
    {
        return await _Service(unitOfWork).DisableAsync(subjectId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CredentialVerificationResult> VerifyAsync(
        IUnitOfWork unitOfWork,
        TotpCredential credential,
        CredentialVerificationContext? context,
        CancellationToken cancellationToken = default
    )
    {
        return await new TotpCredentialVerifier(_Enlist(unitOfWork), fieldEncryptor, timeProvider, optionsMonitor)
            .VerifyAsync(credential, context ?? CredentialVerificationContext.Empty, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<CredentialVerificationResult> VerifyAsync(
        IUnitOfWork unitOfWork,
        RecoveryCodeCredential credential,
        CredentialVerificationContext? context,
        CancellationToken cancellationToken = default
    )
    {
        return await new RecoveryCodeCredentialVerifier(_Enlist(unitOfWork), timeProvider)
            .VerifyAsync(credential, context ?? CredentialVerificationContext.Empty, cancellationToken)
            .ConfigureAwait(false);
    }

    private TotpService _Service(IUnitOfWork unitOfWork) =>
        new(_Enlist(unitOfWork), fieldEncryptor, guidGenerator, timeProvider, optionsMonitor);

    private EnlistedTotpStore _Enlist(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);
        UnitOfWorkEnlistment.RequireActive(unitOfWork, "TOTP authenticator");

        var enlistable =
            store as IEnlistableTotpStore
            ?? throw UnitOfWorkEnlistment.StoreCannotEnlist(store, nameof(IEnlistableTotpStore));

        enlistable.ValidateEnlistment(unitOfWork);
        UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);

        return new EnlistedTotpStore(enlistable, unitOfWork);
    }
}
