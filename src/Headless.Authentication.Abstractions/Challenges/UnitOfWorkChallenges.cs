// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// One unit-of-work handle bound to authentication challenges, returned by <c>unit.Challenges</c>. Every call runs
/// inside that unit's transaction, so it takes effect only when the unit commits.
/// </summary>
/// <remarks>
/// Verification has no counterpart here: <see cref="IChallengeService" /> always commits on its own, so a failed attempt
/// stays counted when the unit rolls back.
/// One binding per unit, created on the first read of <c>unit.Challenges</c>; it owns nothing to dispose. The unit's
/// liveness is checked on each call, so a binding kept past the unit's completion throws on its next call.
/// </remarks>
[PublicAPI]
public sealed class UnitOfWorkChallenges
{
    private readonly IUnitOfWorkChallenges _challenges;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkChallenges(IUnitOfWorkChallenges challenges, IUnitOfWork unitOfWork)
    {
        _challenges = challenges;
        _unitOfWork = unitOfWork;
    }

    /// <summary>Issues a challenge inside the bound unit's transaction and returns its plaintext secret.</summary>
    /// <remarks>
    /// The secret verifies only after the unit commits, so deliver it then, or through a message that commits with the unit.
    /// A challenge the unit rolls back never existed. Its lifetime starts at this call, not at the commit.
    /// </remarks>
    /// <param name="request">The challenge to issue.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The issued challenge and its plaintext secret.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<ChallengeIssued> IssueAsync(
        ChallengeIssueRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return _challenges.IssueAsync(_unitOfWork, request, cancellationToken);
    }

    /// <summary>Revokes the active challenges of a purpose and target inside the bound unit's transaction.</summary>
    /// <param name="purpose">The challenge purpose.</param>
    /// <param name="target">The challenge target.</param>
    /// <param name="tenantId">The tenant to match, or <see langword="null" /> to match every tenant.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>How many challenges were revoked.</returns>
    /// <exception cref="ArgumentException">A purpose, target, or tenant id is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<int> RevokeByTargetAsync(
        string purpose,
        string target,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    )
    {
        return _challenges.RevokeByTargetAsync(_unitOfWork, purpose, target, tenantId, cancellationToken);
    }

    /// <summary>Revokes the active challenges of a purpose and subject inside the bound unit's transaction.</summary>
    /// <param name="purpose">The challenge purpose.</param>
    /// <param name="subjectId">The subject.</param>
    /// <param name="tenantId">The tenant to match, or <see langword="null" /> to match every tenant.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>How many challenges were revoked.</returns>
    /// <exception cref="ArgumentException">A purpose, subject, or tenant id is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<int> RevokeBySubjectAsync(
        string purpose,
        string subjectId,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    )
    {
        return _challenges.RevokeBySubjectAsync(_unitOfWork, purpose, subjectId, tenantId, cancellationToken);
    }
}
