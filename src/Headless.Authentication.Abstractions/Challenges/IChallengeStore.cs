// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Topic file: store request envelopes paired with IChallengeStore.

/// <summary>Store-level creation payload with pre-computed HMAC digest and relative lifetime.</summary>
public sealed record ChallengeStoreCreateRequest
{
    public required Guid ChallengeId { get; init; }
    public string? TenantId { get; init; }
    public required string Purpose { get; init; }
    public required string Target { get; init; }
    public string? SubjectId { get; init; }

    /// <summary>Hash of the subject stamp the challenge is bound to, or <see langword="null"/> when it is unbound.</summary>
    public ReadOnlyMemory<byte>? SubjectStampHash { get; init; }
    public required ReadOnlyMemory<byte> SecretHash { get; init; }
    public required string KeyId { get; init; }
    public required TimeSpan TimeToLive { get; init; }
    public required int MaxAttempts { get; init; }
    public bool InvalidateExistingForTarget { get; init; }

    /// <summary>
    /// Revokes the subject's active challenges for the same purpose and tenant (a <see langword="null"/> tenant matches
    /// only challenges without one) in the transaction that inserts the new challenge. A <see langword="null"/>
    /// <see cref="SubjectId"/> is refused before any write.
    /// </summary>
    public bool InvalidateExistingForSubject { get; init; }
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Store-level verification payload carrying candidate HMAC digests.</summary>
public sealed record ChallengeStoreVerifyRequest
{
    public required Guid ChallengeId { get; init; }
    public required string Purpose { get; init; }
    public required IReadOnlyList<ReadOnlyMemory<byte>> CandidateHashes { get; init; }
    public string? TenantId { get; init; }
    public string? ExpectedTarget { get; init; }

    /// <summary>Hash of the subject's current stamp, or <see langword="null"/> when the caller supplied none.</summary>
    public ReadOnlyMemory<byte>? SubjectStampHash { get; init; }
}

/// <summary>Store-level payload to verify the latest active challenge of a purpose and target.</summary>
public sealed record ChallengeStoreVerifyByTargetRequest
{
    public required string Purpose { get; init; }
    public required string Target { get; init; }
    public string? TenantId { get; init; }

    /// <summary>Computes the candidate digests for the challenge the store selected, from its identifier and key id.</summary>
    public required Func<Guid, string, IReadOnlyList<ReadOnlyMemory<byte>>> ComputeCandidateHashes { get; init; }

    /// <summary>Hash of the subject's current stamp, or <see langword="null"/> when the caller supplied none.</summary>
    public ReadOnlyMemory<byte>? SubjectStampHash { get; init; }
}

/// <summary>
/// Provider contract for durable challenge storage. Implementations evaluate expiry on the store clock and perform
/// attempt-count increment and consumption atomically.
/// </summary>
/// <remarks>
/// A challenge created with a <see cref="ChallengeStoreCreateRequest.SubjectStampHash"/> is consumed only when the verify
/// request carries the same hash. When the secret matches and the stamp hash differs or is absent, the store counts the
/// attempt, leaves the challenge unconsumed, and returns <see cref="ChallengeVerifyFailureReason.SubjectStampChanged"/>.
/// A wrong secret returns <see cref="ChallengeVerifyFailureReason.InvalidSecret"/> whatever the stamp, so a caller without
/// the secret learns nothing about the subject.
/// </remarks>
public interface IChallengeStore
{
    /// <summary>Persists a new challenge row and returns its store-clock timestamps.</summary>
    Task<ChallengeRecord> CreateAsync(ChallengeStoreCreateRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically increments the attempt counter and marks the challenge consumed when one of
    /// <see cref="ChallengeStoreVerifyRequest.CandidateHashes"/> matches the stored digest and the challenge is unbound or
    /// carries the request's <see cref="ChallengeStoreVerifyRequest.SubjectStampHash"/>.
    /// </summary>
    Task<ChallengeVerifyResult> VerifyAndConsumeAsync(
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Locks the latest active challenge for the request's purpose, target, and optional tenant, computes candidate
    /// digests for its identifier and key id, and atomically increments attempts and marks consumed under the
    /// same conditions as <see cref="VerifyAndConsumeAsync"/>.
    /// </summary>
    Task<ChallengeVerifyResult> VerifyAndConsumeByTargetAsync(
        ChallengeStoreVerifyByTargetRequest request,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Verifies a challenge's HMAC digest, purpose, tenant, expected target, subject stamp, expiry, and remaining attempts without
    /// incrementing the attempt counter or consuming the challenge.
    /// </summary>
    Task<ChallengeVerifyResult> PeekAsync(ChallengeStoreVerifyRequest request, CancellationToken cancellationToken);

    /// <summary>Reads a challenge by identifier without requiring an ambient tenant.</summary>
    Task<ChallengeRecord?> GetAsync(Guid challengeId, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes all active (unconsumed and unrevoked) challenges matching the purpose, target, and optional tenant.
    /// When <paramref name="tenantId"/> is <see langword="null"/>, matches across all tenants.
    /// </summary>
    Task<int> RevokeByTargetAsync(string purpose, string target, string? tenantId, CancellationToken cancellationToken);

    /// <summary>
    /// Revokes all active (unconsumed and unrevoked) challenges matching the purpose, subject, and optional tenant.
    /// When <paramref name="tenantId"/> is <see langword="null"/>, matches across all tenants.
    /// </summary>
    Task<int> RevokeBySubjectAsync(
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Lists the challenges of the query's purpose and subjects, optionally tenant-scoped, newest first (ties broken by
    /// identifier). Unless <see cref="ChallengeListQuery.IncludeEnded"/> is set, lists only challenges that are
    /// unconsumed, unrevoked, unexpired on the store clock, and below their attempt cap. The caller validated the query.
    /// </summary>
    Task<ChallengePage> ListForSubjectsAsync(ChallengeListQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes all challenges matching the request's subjects, optional purpose, and optional tenant regardless of
    /// state (active, consumed, revoked, or expired), except unexpired <see cref="ChallengePurpose.TotpReplay"/>
    /// markers judged on the store clock. When <see cref="ChallengeDeleteRequest.Purpose"/> is <see langword="null"/>,
    /// matches every purpose; when <see cref="ChallengeDeleteRequest.TenantId"/> is <see langword="null"/>, matches
    /// every tenant. The caller validated the request.
    /// </summary>
    Task<int> DeleteForSubjectsAsync(ChallengeDeleteRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically acquires a single-use replay marker keyed by <paramref name="markerId"/> for
    /// <paramref name="window"/> on the store clock. Returns <see langword="true"/> if no unexpired marker existed and
    /// this caller acquired it; returns <see langword="false"/> if an unexpired marker is already active.
    /// </summary>
    Task<bool> TryAcquireReplayMarkerAsync(
        Guid markerId,
        string purpose,
        string target,
        string? subjectId,
        TimeSpan window,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes expired, consumed, or revoked challenges past <paramref name="consumedRetention"/> in a bounded batch
    /// using the store clock.
    /// </summary>
    Task<int> PurgeExpiredAsync(TimeSpan consumedRetention, int batchSize, CancellationToken cancellationToken);
}
