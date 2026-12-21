// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Idempotency;

/// <summary>
/// Autonomous durable idempotency: each call runs in its own transaction and commits before it returns, so an
/// admission is visible to every other process at once.
/// </summary>
/// <remarks>
/// <para>
/// An admission is keyed by the current tenant and the caller's idempotency key. Exactly one concurrent admission of
/// a key is <see cref="IdempotentDisposition.Admitted" /> and holds a lease on the key's record; the rest see
/// <see cref="IdempotentDisposition.InFlight" /> until it completes, then <see cref="IdempotentDisposition.Replay" />.
/// When the admitted attempt's lease expires without completing, the next admission takes the operation over, and the
/// expired attempt's completion is refused.
/// </para>
/// <para>
/// To make the operation's own writes commit only while it still owns the key, run them in a unit of work that calls
/// <c>unit.Idempotency.FenceAsync(admission)</c> first and <c>unit.Idempotency.CompleteAsync</c> last. Use
/// <c>unit.Idempotency.AdmitAsync</c> instead of this interface when the admission itself must roll back with the
/// caller's transaction.
/// </para>
/// </remarks>
[PublicAPI]
public interface IIdempotentOperations
{
    /// <summary>Admits <paramref name="key" /> for the request <paramref name="fingerprint" /> identifies.</summary>
    /// <param name="key">The idempotency key.</param>
    /// <param name="fingerprint">The request's fingerprint.</param>
    /// <param name="expectedContract">
    /// The result contract the caller can read; a completed result stored under another contract is a conflict rather
    /// than a replay. <see langword="null" /> accepts any contract.
    /// </param>
    /// <param name="leaseDuration">How long the admitted attempt owns the key unless renewed; the configured default when <see langword="null" />.</param>
    /// <param name="retention">How long the record replays after completion; the configured default when <see langword="null" />.</param>
    /// <param name="cancellationToken">Token used to cancel the database calls.</param>
    /// <returns>The admission.</returns>
    /// <exception cref="ArgumentException">
    /// The key, fingerprint algorithm, expected contract, or current tenant id is invalid.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">A duration is outside its bounds.</exception>
    /// <exception cref="NotSupportedException">
    /// The key's record carries a fingerprint from an algorithm this version does not know.
    /// </exception>
    ValueTask<IdempotentAdmission> AdmitAsync(
        string key,
        IdempotencyFingerprint fingerprint,
        string? expectedContract = null,
        TimeSpan? leaseDuration = null,
        TimeSpan? retention = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Stores the admitted operation's result and ends its lease in one transaction, so later admissions replay it.
    /// </summary>
    /// <param name="admission">The admitted operation.</param>
    /// <param name="result">The result bytes.</param>
    /// <param name="contract">The contract tag the bytes are written under.</param>
    /// <param name="retention">How long the result replays; the admission's retention when <see langword="null" />.</param>
    /// <param name="cancellationToken">Token used to cancel the database calls before the commit.</param>
    /// <returns>A task that completes when the result is committed.</returns>
    /// <exception cref="ArgumentException">The admission is not admitted, or the contract is invalid.</exception>
    /// <exception cref="StaleAdmissionException">
    /// The attempt no longer owns the key (its lease expired, it was taken over, or it already completed); nothing was
    /// stored.
    /// </exception>
    ValueTask CompleteAsync(
        IdempotentAdmission admission,
        ReadOnlyMemory<byte> result,
        string contract,
        TimeSpan? retention = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Records <paramref name="point" /> as the last step the admitted operation finished, with the state it needs to
    /// resume after that step, in its own committed transaction. The next admission of the key after this attempt ends
    /// without completing reads it from <see cref="IdempotentAdmission.RecoveryPoint" />.
    /// </summary>
    /// <remarks>
    /// A later call replaces the earlier point; completion clears it, and a release keeps it. Prefer
    /// <c>unit.Idempotency.SetRecoveryPointAsync</c> when the step's own writes run in a unit of work, so the point
    /// commits or rolls back with them; this autonomous form suits a step whose effect lives outside any database the
    /// unit could join, such as a payment API call.
    /// </remarks>
    /// <param name="admission">The admitted operation.</param>
    /// <param name="point">The finished step's name.</param>
    /// <param name="state">The state the step left behind.</param>
    /// <param name="contract">The contract tag the state is written under.</param>
    /// <param name="cancellationToken">Token used to cancel the database calls before the commit.</param>
    /// <returns>A task that completes when the recovery point is committed.</returns>
    /// <exception cref="ArgumentException">
    /// The admission is not admitted, or the point name, state, or contract is invalid or too long.
    /// </exception>
    /// <exception cref="StaleAdmissionException">The attempt no longer owns the key; nothing was stored.</exception>
    ValueTask SetRecoveryPointAsync(
        IdempotentAdmission admission,
        string point,
        ReadOnlyMemory<byte> state,
        string contract,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gives the admitted operation up without a result, so the next admission of the key proceeds at once.</summary>
    /// <param name="admission">The admitted operation.</param>
    /// <param name="cancellationToken">Token used to cancel the database calls before the commit.</param>
    /// <returns>
    /// <see cref="IdempotentLeaseStatus.Released" /> on success, or when the key is already released; otherwise why
    /// the release was refused, and nothing was written.
    /// </returns>
    /// <exception cref="ArgumentException">The admission is not admitted.</exception>
    ValueTask<IdempotentLeaseStatus> ReleaseAsync(
        IdempotentAdmission admission,
        CancellationToken cancellationToken = default
    );

    /// <summary>Extends the admitted operation's lease to <paramref name="duration" /> from now, by the database clock.</summary>
    /// <param name="admission">The admitted operation.</param>
    /// <param name="duration">The lease's new time to live.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The renewal's result; anything but renewed means the attempt no longer owns the key.</returns>
    /// <remarks>
    /// The status describes this attempt: one that a newer attempt replaced answers
    /// <see cref="IdempotentLeaseStatus.Stale" /> even after that newer attempt released the key. The cache provider
    /// answers <see cref="IdempotentLeaseStatus.Released" /> there instead, because a released cache entry no longer
    /// records which generation released it.
    /// </remarks>
    /// <exception cref="ArgumentException">The admission is not admitted.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="duration" /> is outside the configured lease-duration bounds.
    /// </exception>
    ValueTask<IdempotentLeaseRenewal> RenewAsync(
        IdempotentAdmission admission,
        TimeSpan duration,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads <paramref name="key" />'s current status for the current tenant without taking a row lock or touching
    /// its lease. Cheap enough to poll while waiting on another attempt; a caller that needs the live disposition,
    /// the lease expiry, or the stored result still calls <see cref="AdmitAsync" />.
    /// </summary>
    /// <param name="key">The idempotency key.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>
    /// <see cref="IdempotencyPeekStatus.Absent" /> when no record exists or its retention already elapsed;
    /// <see cref="IdempotencyPeekStatus.Completed" /> when a result is stored; <see cref="IdempotencyPeekStatus.Pending" />
    /// while an attempt holds a live lease; otherwise <see cref="IdempotencyPeekStatus.Released" />.
    /// </returns>
    /// <exception cref="ArgumentException">The key or current tenant id is invalid.</exception>
    ValueTask<IdempotencyPeekStatus> PeekAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the stored result of <paramref name="key" />'s completed operation for the current tenant, without taking
    /// a row lock, touching its lease, or admitting a new attempt.
    /// </summary>
    /// <remarks>
    /// Use it to answer "what happened to my earlier request?" after a client lost the original response, for example
    /// a reconciliation endpoint a payment terminal polls after a timeout. Unlike <see cref="AdmitAsync" />, a key with
    /// no record stays absent: reading never starts an operation.
    /// </remarks>
    /// <param name="key">The idempotency key.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>
    /// The stored result while the record is completed and within its retention; <see langword="null" /> when no
    /// record exists, its operation is still pending, or its retention already elapsed.
    /// </returns>
    /// <exception cref="ArgumentException">The key or current tenant id is invalid.</exception>
    ValueTask<IdempotentResult?> GetResultAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Associates one or more caller-supplied tags (such as a subject or resource identifier) with the admitted
    /// operation's record in its own committed transaction, so settled records can later be replaced or scrubbed by
    /// tag without scanning stored payloads.
    /// </summary>
    /// <remarks>
    /// Fenced like <see cref="SetRecoveryPointAsync" />: the store verifies ownership under the row lock and throws
    /// <see cref="StaleAdmissionException" /> when the attempt no longer owns the key. Adding a tag already associated
    /// with the record is idempotent. Tags survive completion and are removed when the record is purged or reset after
    /// its retention elapses. Prefer <c>unit.Idempotency.AddTagsAsync</c> when the operation's writes run in a unit of
    /// work so tags commit or roll back with them.
    /// </remarks>
    /// <param name="admission">The admitted operation.</param>
    /// <param name="tags">The non-empty collection of tags to associate with the record.</param>
    /// <param name="cancellationToken">Token used to cancel the store calls before the commit.</param>
    /// <returns>A task that completes when the tags are committed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="admission" /> or <paramref name="tags" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">The admission is not admitted, or any tag is empty, invalid, or exceeds the tag limits.</exception>
    /// <exception cref="StaleAdmissionException">The attempt no longer owns the key; nothing was stored.</exception>
    ValueTask AddTagsAsync(
        IdempotentAdmission admission,
        IReadOnlyCollection<string> tags,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Replaces the stored result payload and contract of the settled record for <paramref name="key" /> in the
    /// current tenant, keeping its admission row, fingerprint, lease state, generation, and retention intact.
    /// </summary>
    /// <remarks>
    /// Use this to scrub or replace a completed payload (for example after subject erasure) without deleting the
    /// settled admission row, so retries with the same key replay the replacement instead of re-executing the
    /// operation. Pending or released records are never modified. Prefer <c>unit.Idempotency.ReplaceResultAsync</c>
    /// when scrubbing must commit atomically with business-data erasure.
    /// </remarks>
    /// <param name="key">The idempotency key.</param>
    /// <param name="result">The replacement result bytes.</param>
    /// <param name="contract">The contract tag the replacement bytes are written under.</param>
    /// <param name="expectedContract">
    /// When specified, replaces the record only if its currently stored result uses this contract;
    /// <see langword="null" /> matches any contract.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the store calls before the commit.</param>
    /// <returns>
    /// <see langword="true" /> when a settled record matched and its result was replaced; <see langword="false" />
    /// when no settled record existed or its contract did not match <paramref name="expectedContract" />.
    /// </returns>
    /// <exception cref="ArgumentException">The key, contract, expected contract, or current tenant id is invalid.</exception>
    ValueTask<bool> ReplaceResultAsync(
        string key,
        ReadOnlyMemory<byte> result,
        string contract,
        string? expectedContract = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Replaces the stored result payload and contract of every settled record in the current tenant associated with
    /// <paramref name="tag" />, keeping each record's admission row, fingerprint, lease state, generation, and
    /// retention intact.
    /// </summary>
    /// <remarks>
    /// Matches records by tag metadata (via the tag index on relational and cache stores, or tag sets in memory)
    /// rather than scanning stored payloads. Pending or released records, non-matching records in the same tenant, and
    /// records in other tenants are left untouched. Prefer <c>unit.Idempotency.ReplaceResultsByTagAsync</c> when
    /// scrubbing must commit atomically with business-data erasure.
    /// </remarks>
    /// <param name="tag">The tag to match.</param>
    /// <param name="result">The replacement result bytes.</param>
    /// <param name="contract">The contract tag the replacement bytes are written under.</param>
    /// <param name="expectedContract">
    /// When specified, replaces only settled records whose currently stored result uses this contract;
    /// <see langword="null" /> matches any contract.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the store calls before the commit.</param>
    /// <returns>The number of settled records whose result was replaced.</returns>
    /// <exception cref="ArgumentException">The tag, contract, expected contract, or current tenant id is invalid.</exception>
    ValueTask<int> ReplaceResultsByTagAsync(
        string tag,
        ReadOnlyMemory<byte> result,
        string contract,
        string? expectedContract = null,
        CancellationToken cancellationToken = default
    );
}
