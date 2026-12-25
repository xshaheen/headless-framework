// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// The enlisted TOTP surface behind <c>unit.Totp</c>: every call runs inside the unit's own transaction, so the unit's
/// commit makes it durable and its rollback undoes it.
/// </summary>
/// <remarks>
/// A singleton registered by <c>AddHeadlessAuthentication</c>. It holds no unit: the caller's handle arrives per call,
/// and the call refuses a unit it cannot write inside before any command runs. Enlisted calls are never retried.
/// Application code reaches it through <c>unit.Totp</c> rather than directly.
/// </remarks>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkTotp : IUnitOfWorkFeature
{
    /// <summary>Confirms a pending enrollment inside <paramref name="unitOfWork" />'s transaction and returns its recovery codes.</summary>
    /// <remarks>
    /// Show the recovery codes only after the unit commits: a rollback leaves the enrollment pending and its codes
    /// never existed. The setup's lifetime is checked at this call, not at the commit.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="subjectId">The subject that owns the authenticator.</param>
    /// <param name="code">The code from the authenticator app.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The recovery codes, or why the setup was not confirmed.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectId" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<TotpConfirmResult> ConfirmSetupAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        string code,
        CancellationToken cancellationToken = default
    );

    /// <summary>Replaces the recovery codes inside <paramref name="unitOfWork" />'s transaction and returns the new ones.</summary>
    /// <remarks>
    /// Show the new codes only after the unit commits: a rollback keeps the old ones.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="subjectId">The subject that owns the authenticator.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The new codes, or <see langword="null" /> when the subject has no confirmed authenticator.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectId" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Removes the authenticator and its recovery codes inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="subjectId">The subject that owns the authenticator.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>Whether an authenticator existed.</returns>
    /// <exception cref="ArgumentException"><paramref name="subjectId" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<bool> DisableAsync(IUnitOfWork unitOfWork, string subjectId, CancellationToken cancellationToken = default);

    /// <summary>Verifies an authenticator code and records its use inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <remarks>
    /// A rollback makes the code usable again until its time window ends, and a failed code leaves no trace. Count failed
    /// attempts outside the unit, before this call, or a caller that rolls back can guess without limit.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="credential">The subject and the code to verify.</param>
    /// <param name="context">Request details; its tenant applies when the enrollment has none.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The verified subject, or why the code was refused.</returns>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<CredentialVerificationResult> VerifyAsync(
        IUnitOfWork unitOfWork,
        TotpCredential credential,
        CredentialVerificationContext? context,
        CancellationToken cancellationToken = default
    );

    /// <summary>Verifies a recovery code and consumes it inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <remarks>
    /// A rollback makes the recovery code usable again. Count failed attempts outside the unit, before this call, or a
    /// caller that rolls back can guess without limit.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="credential">The subject and the recovery code to verify.</param>
    /// <param name="context">Request details; its tenant applies when the enrollment has none.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The verified subject, or why the code was refused.</returns>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<CredentialVerificationResult> VerifyAsync(
        IUnitOfWork unitOfWork,
        RecoveryCodeCredential credential,
        CredentialVerificationContext? context,
        CancellationToken cancellationToken = default
    );
}
