// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// One unit-of-work handle bound to TOTP authenticators, returned by <c>unit.Totp</c>. Every call runs inside that unit's
/// transaction, so it takes effect only when the unit commits.
/// </summary>
/// <remarks>
/// Starting a setup has no counterpart here: <see cref="ITotpService.BeginSetupAsync" /> commits on its own, because a pending
/// setup grants nothing until it is confirmed.
/// One binding per unit, created on the first read of <c>unit.Totp</c>; it owns nothing to dispose. The unit's liveness is
/// checked on each call, so a binding kept past the unit's completion throws on its next call.
/// </remarks>
[PublicAPI]
public sealed class UnitOfWorkTotp
{
    private readonly IUnitOfWorkTotp _totp;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkTotp(IUnitOfWorkTotp totp, IUnitOfWork unitOfWork)
    {
        _totp = totp;
        _unitOfWork = unitOfWork;
    }

    /// <summary>Confirms a pending enrollment inside the bound unit's transaction and returns its recovery codes.</summary>
    /// <remarks>
    /// Show the recovery codes only after the unit commits: a rollback leaves the enrollment pending and its codes
    /// never existed. The setup's lifetime is checked at this call, not at the commit. A wrong code leaves no trace, so
    /// count attempts outside the unit, before this call.
    /// </remarks>
    /// <param name="subjectId">The subject that owns the authenticator.</param>
    /// <param name="code">The code from the authenticator app.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The recovery codes, or why the setup was not confirmed.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectId" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<TotpConfirmResult> ConfirmSetupAsync(
        string subjectId,
        string code,
        CancellationToken cancellationToken = default
    )
    {
        return _totp.ConfirmSetupAsync(_unitOfWork, subjectId, code, cancellationToken);
    }

    /// <summary>Replaces the recovery codes inside the bound unit's transaction and returns the new ones.</summary>
    /// <remarks>
    /// Show the new codes only after the unit commits: a rollback keeps the old ones.
    /// </remarks>
    /// <param name="subjectId">The subject that owns the authenticator.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The new codes, or <see langword="null" /> when the subject has no confirmed authenticator.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectId" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(
        string subjectId,
        CancellationToken cancellationToken = default
    )
    {
        return _totp.RegenerateRecoveryCodesAsync(_unitOfWork, subjectId, cancellationToken);
    }

    /// <summary>Removes the authenticator and its recovery codes inside the bound unit's transaction.</summary>
    /// <param name="subjectId">The subject that owns the authenticator.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>Whether an authenticator existed.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectId" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken = default)
    {
        return _totp.DisableAsync(_unitOfWork, subjectId, cancellationToken);
    }

    /// <summary>Verifies an authenticator code and records its use inside the bound unit's transaction.</summary>
    /// <remarks>
    /// A rollback makes the code usable again until its time window ends, and a failed code leaves no trace. Count failed
    /// attempts outside the unit, before this call, or a caller that rolls back can guess without limit.
    /// </remarks>
    /// <param name="credential">The subject and the code to verify.</param>
    /// <param name="context">Request details; its tenant applies when the enrollment has none.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The verified subject, or why the code was refused.</returns>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<CredentialVerificationResult> VerifyAsync(
        TotpCredential credential,
        CredentialVerificationContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        return _totp.VerifyAsync(_unitOfWork, credential, context, cancellationToken);
    }

    /// <summary>Verifies a recovery code and consumes it inside the bound unit's transaction.</summary>
    /// <remarks>
    /// A rollback makes the recovery code usable again. Count failed attempts outside the unit, before this call, or a
    /// caller that rolls back can guess without limit.
    /// </remarks>
    /// <param name="credential">The subject and the recovery code to verify.</param>
    /// <param name="context">Request details; its tenant applies when the enrollment has none.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The verified subject, or why the code was refused.</returns>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<CredentialVerificationResult> VerifyAsync(
        RecoveryCodeCredential credential,
        CredentialVerificationContext? context = null,
        CancellationToken cancellationToken = default
    )
    {
        return _totp.VerifyAsync(_unitOfWork, credential, context, cancellationToken);
    }
}
