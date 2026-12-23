// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// The enlisted challenge surface behind <c>unit.Challenges</c>: every call runs inside the unit's own transaction, so the
/// unit's commit makes it durable and its rollback undoes it.
/// </summary>
/// <remarks>
/// A singleton registered by <c>AddHeadlessAuthentication</c>. It holds no unit: the caller's handle arrives per call,
/// and the call refuses a unit it cannot write inside before any command runs. Enlisted calls are never retried.
/// Application code reaches it through <c>unit.Challenges</c> rather than directly.
/// </remarks>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkChallenges : IUnitOfWorkFeature
{
    /// <summary>Issues a challenge inside <paramref name="unitOfWork" />'s transaction and returns its plaintext secret.</summary>
    /// <remarks>
    /// The secret verifies only after the unit commits, so deliver it then, or through a message that commits with the unit.
    /// A challenge the unit rolls back never existed. Its lifetime starts at this call, not at the commit.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="request">The challenge to issue.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The issued challenge and its plaintext secret.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<ChallengeIssued> IssueAsync(
        IUnitOfWork unitOfWork,
        ChallengeIssueRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>Revokes the active challenges of a purpose and target inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="purpose">The challenge purpose.</param>
    /// <param name="target">The challenge target.</param>
    /// <param name="tenantId">The tenant to match, or <see langword="null" /> to match every tenant.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>How many challenges were revoked.</returns>
    /// <exception cref="ArgumentException">A purpose, target, or tenant id is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<int> RevokeByTargetAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken = default
    );

    /// <summary>Revokes the active challenges of a purpose and subject inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="purpose">The challenge purpose.</param>
    /// <param name="subjectId">The subject.</param>
    /// <param name="tenantId">The tenant to match, or <see langword="null" /> to match every tenant.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>How many challenges were revoked.</returns>
    /// <exception cref="ArgumentException">A purpose, subject, or tenant id is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<int> RevokeBySubjectAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken = default
    );
}
