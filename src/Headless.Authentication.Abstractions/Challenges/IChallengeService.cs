// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

/// <summary>
/// Application-facing service for issuing, verifying, revoking, and purging hashed, purpose-bound, single-use
/// verification challenges (OTPs, magic links, invitations, and contact verification codes).
/// </summary>
public interface IChallengeService
{
    /// <summary>Issues a new challenge and returns its plaintext secret for out-of-band delivery.</summary>
    Task<ChallengeIssued> IssueAsync(ChallengeIssueRequest request, CancellationToken cancellationToken = default);

    /// <summary>Verifies and atomically consumes a challenge by its identifier.</summary>
    Task<ChallengeVerifyResult> VerifyAsync(
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Verifies and atomically consumes a self-describing opaque token issued with
    /// <see cref="ChallengeSecretKind.OpaqueToken"/>. Refuses a challenge bound to a subject stamp: use the
    /// <see cref="ChallengeVerifyOpaqueTokenRequest"/> overload for one.
    /// </summary>
    Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        string purpose,
        string token,
        string? tenantId = null,
        string? expectedTarget = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Verifies and atomically consumes a self-describing opaque token, optionally checking the subject's current
    /// stamp.
    /// </summary>
    Task<ChallengeVerifyResult> VerifyOpaqueTokenAsync(
        ChallengeVerifyOpaqueTokenRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Verifies a challenge without consuming it or incrementing its attempt counter (e.g., for invitation preview).
    /// </summary>
    Task<ChallengeVerifyResult> PeekAsync(
        ChallengeVerifyRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Verifies a self-describing opaque token without consuming it or incrementing its attempt counter. Refuses a
    /// challenge bound to a subject stamp: use the <see cref="ChallengeVerifyOpaqueTokenRequest"/> overload for one.
    /// </summary>
    Task<ChallengeVerifyResult> PeekOpaqueTokenAsync(
        string purpose,
        string token,
        string? tenantId = null,
        string? expectedTarget = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Verifies a self-describing opaque token, optionally checking the subject's current stamp, without consuming it or
    /// incrementing its attempt counter.
    /// </summary>
    Task<ChallengeVerifyResult> PeekOpaqueTokenAsync(
        ChallengeVerifyOpaqueTokenRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>Verifies and atomically consumes the latest active challenge for a purpose and target.</summary>
    Task<ChallengeVerifyResult> VerifyByTargetAsync(
        ChallengeVerifyByTargetRequest request,
        CancellationToken cancellationToken = default
    );

    /// <summary>Revokes active challenges for the specified purpose and target (across all tenants when <paramref name="tenantId"/> is null).</summary>
    Task<int> RevokeByTargetAsync(
        string purpose,
        string target,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Revokes active challenges for the specified purpose and subject (across all tenants when <paramref name="tenantId"/> is null).</summary>
    Task<int> RevokeBySubjectAsync(
        string purpose,
        string subjectId,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Lists the challenges of one purpose issued to the query's subjects, newest first, with the total count across
    /// pages. By default only challenges that can still verify are listed.
    /// </summary>
    /// <remarks>
    /// Reads committed rows on its own connection, so a challenge an open unit of work issued or revoked shows its
    /// committed state. Expiry is judged on the store clock.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The purpose, a subject id, or the tenant id is invalid, the subject list is empty, longer than
    /// <see cref="ChallengeFieldLimits.ListSubjectIdsMaxCount"/>, or repeats an id.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The offset is negative, or the limit is outside 1 to <see cref="ChallengeFieldLimits.ListLimitMax"/>.</exception>
    Task<ChallengePage> ListForSubjectsAsync(ChallengeListQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the challenges issued to the request's subjects regardless of state (active, consumed, revoked, or
    /// expired), optionally scoped to one purpose and/or tenant.
    /// </summary>
    /// <remarks>
    /// Commits on its own connection. To delete challenges atomically with other writes, call
    /// <see cref="UnitOfWorkChallenges.DeleteForSubjectsAsync"/> on <c>unit.Challenges</c>. Unexpired
    /// <see cref="ChallengePurpose.TotpReplay"/> markers are preserved so deleting challenges cannot re-open a TOTP
    /// replay window; expired markers are deleted.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// The subject list is empty, longer than <see cref="ChallengeFieldLimits.DeleteSubjectIdsMaxCount"/>, or repeats
    /// an id, or a subject id, purpose, or tenant id is invalid.
    /// </exception>
    Task<int> DeleteForSubjectsAsync(ChallengeDeleteRequest request, CancellationToken cancellationToken = default);

    /// <summary>Purges expired, consumed, and revoked challenges past retention in a bounded batch.</summary>
    Task<int> PurgeExpiredAsync(int batchSize = 500, CancellationToken cancellationToken = default);
}
