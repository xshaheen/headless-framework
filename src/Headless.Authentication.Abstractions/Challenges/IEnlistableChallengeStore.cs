// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// Optional capability of an <see cref="IChallengeStore" />: its writes can also run inside a caller's unit of work. A store that
/// does not implement it keeps working, and <c>unit.Challenges</c> refuses it.
/// </summary>
/// <remarks>
/// Each member does what its <see cref="IChallengeStore" /> counterpart does, on the unit's own transaction: it opens no
/// connection, commits nothing, and retries nothing, so the unit's outcome alone decides whether the write happened.
/// The caller runs <see cref="ValidateEnlistment" /> first.
/// </remarks>
[PublicAPI]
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
}
