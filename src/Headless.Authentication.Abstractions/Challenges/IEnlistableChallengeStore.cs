// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// Optional capability of an <see cref="IChallengeStore" />: its writes can also run inside a caller's unit of work. A store that
/// does not implement it keeps working, and <c>unit.Challenges</c> refuses it.
/// </summary>
/// <remarks>
/// Each <c>*EnlistedAsync</c> member does what its <see cref="IChallengeStore" /> counterpart does, on the unit's own
/// transaction: it opens no connection, commits nothing, and retries nothing, so the unit's outcome alone decides whether
/// the write happened. The caller runs <see cref="ValidateEnlistment" /> first. <see cref="CountFailedAttemptAsync" /> is
/// the one exception: it commits on its own, after the unit failed.
/// </remarks>
public interface IEnlistableChallengeStore : IChallengeStore
{
    /// <summary>Throws unless this store can write inside <paramref name="unitOfWork" />. Runs no command.</summary>
    /// <param name="unitOfWork">The active unit of work.</param>
    /// <exception cref="InvalidOperationException">
    /// The unit carries no transaction this store can write through, or runs on another database.
    /// </exception>
    void ValidateEnlistment(IUnitOfWork unitOfWork);

    /// <summary>Persists a new challenge inside the unit's transaction.</summary>
    Task<ChallengeRecord> CreateEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreCreateRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Verifies and consumes a challenge inside the unit's transaction, as <see cref="IChallengeStore.VerifyAndConsumeAsync" />
    /// does, keeping the challenge locked against other verifiers until the unit ends.
    /// </summary>
    /// <returns>The result, and the challenge the call counted a failed attempt on, if any.</returns>
    Task<ChallengeStoreVerifyOutcome> VerifyAndConsumeEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Verifies and consumes the latest active challenge of a purpose and target inside the unit's transaction, as
    /// <see cref="IChallengeStore.VerifyAndConsumeByTargetAsync" /> does, keeping it locked until the unit ends.
    /// </summary>
    /// <returns>The result, and the challenge the call counted a failed attempt on, if any.</returns>
    Task<ChallengeStoreVerifyOutcome> VerifyAndConsumeByTargetEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreVerifyByTargetRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Counts one failed attempt on a challenge, on the store's own connection, committing at once. Called after a unit
    /// that counted the attempt failed, so a rollback never refunds a wrong guess.
    /// </summary>
    /// <remarks>
    /// Increments the attempt counter of an unconsumed, unrevoked challenge below its cap, and never consumes it. A
    /// challenge that was consumed, revoked, purged, or exhausted meanwhile is left as it is.
    /// </remarks>
    /// <returns><see langword="true" /> when the counter was incremented.</returns>
    Task<bool> CountFailedAttemptAsync(Guid challengeId, CancellationToken cancellationToken);

    /// <summary>Revokes the active challenges of a purpose and target inside the unit's transaction.</summary>
    Task<int> RevokeByTargetEnlistedAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken
    );

    /// <summary>Revokes the active challenges of a purpose and subject inside the unit's transaction.</summary>
    Task<int> RevokeBySubjectEnlistedAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes all challenges matching the request's subjects, optional purpose, and optional tenant inside the unit's
    /// transaction, regardless of state, except unexpired <see cref="ChallengePurpose.TotpReplay"/> markers judged on
    /// the store clock.
    /// </summary>
    Task<int> DeleteForSubjectsEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeDeleteRequest request,
        CancellationToken cancellationToken
    );
}
