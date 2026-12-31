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

    /// <summary>Verifies and consumes a challenge by its identifier inside <paramref name="unitOfWork" />'s transaction.</summary>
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
    /// <param name="unitOfWork">The unit whose transaction holds the consumption.</param>
    /// <param name="request">The challenge and secret to verify.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The outcome. A refusal is returned, not thrown, and leaves the unit active.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<ChallengeVerifyResult> VerifyAsync(
        IUnitOfWork unitOfWork,
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Verifies and consumes a self-describing opaque token inside <paramref name="unitOfWork" />'s transaction, optionally
    /// checking the subject's current stamp.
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
    /// <param name="unitOfWork">The unit whose transaction holds the consumption.</param>
    /// <param name="request">The token to verify.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The outcome. A malformed token returns <see cref="ChallengeVerifyFailureReason.NotFound" />.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        IUnitOfWork unitOfWork,
        ChallengeVerifyOpaqueTokenRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Verifies and consumes the latest active challenge of a purpose and target inside <paramref name="unitOfWork" />'s
    /// transaction.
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
    /// <param name="unitOfWork">The unit whose transaction holds the consumption.</param>
    /// <param name="request">The purpose, target, and secret to verify.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The outcome. A refusal is returned, not thrown, and leaves the unit active.</returns>
    /// <exception cref="ArgumentException">A field of <paramref name="request" /> is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit is no longer active, or the configured store cannot write inside it.
    /// </exception>
    Task<ChallengeVerifyResult> VerifyByTargetAsync(
        IUnitOfWork unitOfWork,
        ChallengeVerifyByTargetRequest request,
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

    /// <summary>
    /// Deletes the challenges issued to the request's subjects regardless of state inside
    /// <paramref name="unitOfWork" />'s transaction, preserving unexpired <see cref="ChallengePurpose.TotpReplay"/>
    /// markers.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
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
    Task<int> DeleteForSubjectsAsync(
        IUnitOfWork unitOfWork,
        ChallengeDeleteRequest request,
        CancellationToken cancellationToken = default
    );
}
