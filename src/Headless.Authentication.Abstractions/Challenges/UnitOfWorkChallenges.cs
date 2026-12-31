// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Authentication;

/// <summary>
/// One unit-of-work handle bound to authentication challenges, returned by <c>unit.Challenges</c>. Every call runs
/// inside that unit's transaction, so it takes effect only when the unit commits.
/// </summary>
/// <remarks>
/// Peeking, listing, and replay markers have no counterpart here: they go through <see cref="IChallengeService" />.
/// One binding per unit, created on the first read of <c>unit.Challenges</c>; it owns nothing to dispose. The unit's
/// liveness is checked on each call, so a binding kept past the unit's completion throws on its next call.
/// </remarks>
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

    /// <summary>Verifies and consumes a challenge by its identifier inside the bound unit's transaction.</summary>
    /// <remarks>
    /// <para>
    /// The consumption is part of the unit: once the unit commits the challenge is spent, and if it rolls back the same
    /// secret verifies again. Other verifiers of the challenge wait until the unit ends, so verify before slow work.
    /// </para>
    /// <para>
    /// A failed attempt (<see cref="ChallengeVerifyFailureReason.InvalidSecret" /> or
    /// <see cref="ChallengeVerifyFailureReason.SubjectStampChanged" />) is counted in the unit and, when the unit fails, counted
    /// again on the store's own connection, so a rollback never refunds a wrong guess. A rehearsal pass is not counted again,
    /// because the block runs again and counts it itself. Counting is at least once: a process that stops between the
    /// rollback and the recount loses that attempt, and a unit whose commit is in doubt, or that is retried after a failed
    /// commit, can count it twice.
    /// </para>
    /// </remarks>
    /// <param name="request">The challenge and secret to verify.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The outcome. A refusal is returned, not thrown, and leaves the unit active.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<ChallengeVerifyResult> VerifyAsync(
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return _challenges.VerifyAsync(_unitOfWork, request, cancellationToken);
    }

    /// <summary>
    /// Verifies and consumes a self-describing opaque token inside the bound unit's transaction. Refuses a challenge bound
    /// to a subject stamp: use the <see cref="ChallengeVerifyOpaqueTokenRequest" /> overload for one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The consumption is part of the unit: once the unit commits the challenge is spent, and if it rolls back the same
    /// secret verifies again. Other verifiers of the challenge wait until the unit ends, so verify before slow work.
    /// </para>
    /// <para>
    /// A failed attempt (<see cref="ChallengeVerifyFailureReason.InvalidSecret" /> or
    /// <see cref="ChallengeVerifyFailureReason.SubjectStampChanged" />) is counted in the unit and, when the unit fails, counted
    /// again on the store's own connection, so a rollback never refunds a wrong guess. A rehearsal pass is not counted again,
    /// because the block runs again and counts it itself. Counting is at least once: a process that stops between the
    /// rollback and the recount loses that attempt, and a unit whose commit is in doubt, or that is retried after a failed
    /// commit, can count it twice.
    /// </para>
    /// </remarks>
    /// <param name="purpose">The expected purpose.</param>
    /// <param name="token">The token returned as <see cref="ChallengeIssued.Secret" />.</param>
    /// <param name="tenantId">The tenant to match, or <see langword="null" /> to match the challenge's own.</param>
    /// <param name="expectedTarget">The target the challenge must carry, or <see langword="null" /> for any.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The outcome. A malformed token returns <see cref="ChallengeVerifyFailureReason.NotFound" />.</returns>
    /// <exception cref="ArgumentException">The purpose, tenant id, or expected target is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        string purpose,
        string token,
        string? tenantId = null,
        string? expectedTarget = null,
        CancellationToken cancellationToken = default
    )
    {
        return _challenges.VerifyOpaqueTokenAsync(
            _unitOfWork,
            new ChallengeVerifyOpaqueTokenRequest
            {
                Purpose = purpose,
                Token = token,
                TenantId = tenantId,
                ExpectedTarget = expectedTarget,
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Verifies and consumes a self-describing opaque token inside the bound unit's transaction, optionally checking the
    /// subject's current stamp.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The consumption is part of the unit: once the unit commits the challenge is spent, and if it rolls back the same
    /// secret verifies again. Other verifiers of the challenge wait until the unit ends, so verify before slow work.
    /// </para>
    /// <para>
    /// A failed attempt (<see cref="ChallengeVerifyFailureReason.InvalidSecret" /> or
    /// <see cref="ChallengeVerifyFailureReason.SubjectStampChanged" />) is counted in the unit and, when the unit fails, counted
    /// again on the store's own connection, so a rollback never refunds a wrong guess. A rehearsal pass is not counted again,
    /// because the block runs again and counts it itself. Counting is at least once: a process that stops between the
    /// rollback and the recount loses that attempt, and a unit whose commit is in doubt, or that is retried after a failed
    /// commit, can count it twice.
    /// </para>
    /// </remarks>
    /// <param name="request">The token to verify.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The outcome. A malformed token returns <see cref="ChallengeVerifyFailureReason.NotFound" />.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        ChallengeVerifyOpaqueTokenRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return _challenges.VerifyOpaqueTokenAsync(_unitOfWork, request, cancellationToken);
    }

    /// <summary>
    /// Verifies and consumes the latest active challenge of a purpose and target inside the bound unit's transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The consumption is part of the unit: once the unit commits the challenge is spent, and if it rolls back the same
    /// secret verifies again. Other verifiers of the challenge wait until the unit ends, so verify before slow work.
    /// </para>
    /// <para>
    /// A failed attempt (<see cref="ChallengeVerifyFailureReason.InvalidSecret" /> or
    /// <see cref="ChallengeVerifyFailureReason.SubjectStampChanged" />) is counted in the unit and, when the unit fails, counted
    /// again on the store's own connection, so a rollback never refunds a wrong guess. A rehearsal pass is not counted again,
    /// because the block runs again and counts it itself. Counting is at least once: a process that stops between the
    /// rollback and the recount loses that attempt, and a unit whose commit is in doubt, or that is retried after a failed
    /// commit, can count it twice.
    /// </para>
    /// </remarks>
    /// <param name="request">The purpose, target, and secret to verify.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The outcome. A refusal is returned, not thrown, and leaves the unit active.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<ChallengeVerifyResult> VerifyByTargetAsync(
        ChallengeVerifyByTargetRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return _challenges.VerifyByTargetAsync(_unitOfWork, request, cancellationToken);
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

    /// <summary>
    /// Deletes the challenges issued to the request's subjects regardless of state inside the bound unit's transaction,
    /// preserving unexpired <see cref="ChallengePurpose.TotpReplay"/> markers.
    /// </summary>
    /// <param name="request">The subjects and optional purpose and tenant filters.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>How many challenges were deleted.</returns>
    /// <exception cref="ArgumentException">
    /// The subject list is empty, longer than <see cref="ChallengeFieldLimits.DeleteSubjectIdsMaxCount" />, or repeats
    /// an id, or a subject id, purpose, or tenant id is invalid.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    public Task<int> DeleteForSubjectsAsync(
        ChallengeDeleteRequest request,
        CancellationToken cancellationToken = default
    )
    {
        return _challenges.DeleteForSubjectsAsync(_unitOfWork, request, cancellationToken);
    }
}
