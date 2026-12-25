// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// Optional capability of an <see cref="ITotpStore" />: its writes can also run inside a caller's unit of work. A store that does
/// not implement it keeps working, and <c>unit.Totp</c> refuses it.
/// </summary>
/// <remarks>
/// Each member does what its <see cref="ITotpStore" /> counterpart does, on the unit's own transaction: it opens no connection,
/// commits nothing, and retries nothing, so the unit's outcome alone decides whether the write happened. A row a member
/// wrote stays locked until the unit ends, so no other caller can use the same code or recovery code meanwhile.
/// The caller runs <see cref="ValidateEnlistment" /> first.
/// </remarks>
[PublicAPI]
public interface IEnlistableTotpStore : ITotpStore
{
    /// <summary>Throws unless this store can write inside <paramref name="unitOfWork" />. Runs no command.</summary>
    /// <param name="unitOfWork">The active unit of work.</param>
    /// <exception cref="InvalidOperationException">
    /// The unit carries no transaction this store can write through, or runs on another database.
    /// </exception>
    void ValidateEnlistment(IUnitOfWork unitOfWork);

    /// <summary>Reads the authenticator inside the unit's transaction, with the unit's own writes.</summary>
    /// <remarks>
    /// Take the row's write lock here and keep it until the unit ends: the caller usually writes the row next, so two units
    /// that each keep a shared lock from a plain read deadlock. Lock only a row that exists. A lock on an absent subject's key
    /// can make other subjects wait for the unit.
    /// </remarks>
    Task<TotpAuthenticatorStoreRecord?> GetEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        CancellationToken cancellationToken
    );

    /// <summary>Confirms a pending enrollment and stores its recovery codes inside the unit's transaction.</summary>
    Task<DateTimeOffset?> TryConfirmEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    );

    /// <summary>Records a time step as used inside the unit's transaction.</summary>
    Task<bool> TryAdvanceStepEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken cancellationToken
    );

    /// <summary>Consumes one recovery code inside the unit's transaction.</summary>
    Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    );

    /// <summary>Replaces the recovery codes of a confirmed authenticator inside the unit's transaction.</summary>
    Task<bool> ReplaceRecoveryCodesEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes the authenticator and its recovery codes inside the unit's transaction.</summary>
    Task<bool> DisableEnlistedAsync(IUnitOfWork unitOfWork, string subjectId, CancellationToken cancellationToken);
}
