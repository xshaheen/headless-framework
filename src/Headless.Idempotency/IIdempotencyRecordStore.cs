// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Idempotency;

/// <summary>
/// The provider seam behind durable idempotency: the record table, whose rows carry their own lease, read and written
/// inside a unit of work.
/// </summary>
/// <remarks>
/// <para>
/// A record is one row per <see cref="IdempotencyRecordKey" /> holding the fingerprint and its algorithm tag, the
/// attempt's lease (<see cref="Headless.Fencing.RowLeaseSnapshot" />: generation, state, expiry; a settled lease is
/// <see cref="IdempotencyRecordStatus.Completed" />, any other <see cref="IdempotencyRecordStatus.Pending" />), the
/// result bytes and contract, the last recovery point (its name, state bytes, and contract, all present or all
/// absent), and <c>retention_until</c>. Generations come from one store-wide sequence the provider's schema step
/// creates, drawn only after the record's row lock is held, so they grow per key even across a purge of the row. Every
/// time comparison uses the database clock read after the row lock is held, never the application clock.
/// </para>
/// <para>
/// Every enlisted verb runs inside the unit (a relational provider on its connection and transaction), never commits,
/// and never retries; each is preceded by <see cref="ValidateEnlistment" />, which decides what kind of unit the
/// provider can write through. Every verb that reads or writes a record takes, or already holds, an
/// update-intent row lock that lasts until the transaction ends, so admissions, fences, renewals, completions, and
/// releases of one key serialize on that single row. Every write that sets <c>retention_until</c> sets it to the later
/// of its current value and the database clock plus the given retention, so retention is only ever extended. Argument,
/// tenant, and unit-state checks happen before a call reaches the store. A provider package registers the
/// implementation; application code never calls it.
/// </para>
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IIdempotencyRecordStore
{
    /// <summary>
    /// Begins an owned unit of work the enlisted verbs accept (for a relational provider, on a new connection to its
    /// configured database), so an autonomous call can change the record in a unit it commits.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel opening the connection and beginning the transaction.</param>
    /// <returns>The begun unit, which <see cref="ValidateEnlistment" /> accepts.</returns>
    ValueTask<IUnitOfWork> BeginOwnedUnitAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Throws when <paramref name="unitOfWork" /> cannot host this provider's commands. A relational provider refuses a
    /// unit without a live transaction of its own provider, on a different database than the one configured, or on a
    /// connection that is not open; an in-process provider refuses a unit whose work commits in a database.
    /// </summary>
    /// <param name="unitOfWork">The active unit of work.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the command.</exception>
    void ValidateEnlistment(IUnitOfWork unitOfWork);

    /// <summary>
    /// Admits a new record in one step when absent, or locks and returns the existing record unchanged. Never raises a
    /// unique-key violation, even when concurrent callers insert the same key: a losing insert waits for and then locks
    /// the winner's row.
    /// </summary>
    /// <remarks>
    /// An inserted row is already admitted: <see cref="IdempotencyRecordStatus.Pending" /> with
    /// <paramref name="fingerprint" />, a newly drawn generation, a lease expiring <paramref name="leaseDuration" />
    /// after the database clock, no result, and <c>retention_until</c> at the database clock plus
    /// <paramref name="retention" />. An existing row is returned unchanged.
    /// </remarks>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The record key.</param>
    /// <param name="fingerprint">The fingerprint an inserted row carries.</param>
    /// <param name="leaseDuration">How long an inserted row's admitted attempt owns the key, from the database clock.</param>
    /// <param name="retention">The inserted row's retention from the database clock.</param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>The inserted-and-admitted record (<see cref="IdempotencyRecordState.Inserted" /> is <see langword="true" />), or the locked existing record.</returns>
    ValueTask<IdempotencyRecordState> LockOrAdmitAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        IdempotencyFingerprint fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Locks an existing record for update and returns it, without inserting. The lock is update-intent, never shared,
    /// and lasts until the transaction ends: a fence holds it while its unit writes, and an admission waiting behind a
    /// shared lock would deadlock against that unit's own completion.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The record key.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The locked record, or <see langword="null" /> when none exists.</returns>
    ValueTask<IdempotencyRecordState?> LockAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Admits a new attempt on the record this transaction already locked: draws the next generation from the store's
    /// sequence, sets the lease to expire <paramref name="leaseDuration" /> after the database clock, and writes state
    /// <see cref="IdempotencyRecordStatus.Pending" />, <paramref name="fingerprint" /> and its algorithm, no result or
    /// contract, and retention extended. A record past its retention is reset in place this way. The recovery point is
    /// kept when <paramref name="keepRecoveryPoint" /> is set and cleared otherwise.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The record key.</param>
    /// <param name="fingerprint">The admitted request's fingerprint.</param>
    /// <param name="leaseDuration">How long the admitted attempt owns the key, from the database clock.</param>
    /// <param name="retention">The retention to extend to, from the database clock.</param>
    /// <param name="keepRecoveryPoint">
    /// Whether the new attempt resumes the earlier one, so its recovery point stays; otherwise it is cleared.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The granted generation and lease expiry.</returns>
    ValueTask<IdempotencyRecordGrant> AdmitAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        IdempotencyFingerprint fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retention,
        bool keepRecoveryPoint,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically verifies under the row's update-intent lock that <paramref name="generation" /> still holds a live
    /// lease and stores the result: state <see cref="IdempotencyRecordStatus.Completed" />, the result bytes and
    /// contract, no lease expiry (the generation is kept), no recovery point, and retention extended. Throws
    /// <see cref="StaleAdmissionException" /> and writes nothing when the attempt no longer owns the key (including a
    /// second completion by the same generation).
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The record key.</param>
    /// <param name="generation">The completing attempt's generation.</param>
    /// <param name="result">The result bytes.</param>
    /// <param name="contract">The result's contract tag.</param>
    /// <param name="retention">The retention to extend to, from the database clock.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>A task that completes when the row is written.</returns>
    /// <exception cref="StaleAdmissionException">The attempt no longer owns the key.</exception>
    ValueTask CompleteAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        ReadOnlyMemory<byte> result,
        string contract,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically verifies under the row's update-intent lock that <paramref name="generation" /> still holds a live
    /// lease and frees the record for the next admission: state <see cref="IdempotencyRecordStatus.Pending" /> with no
    /// active lease, the recovery point kept, and retention extended. A record this generation already released reports
    /// <see cref="IdempotentLeaseStatus.Released" /> and writes nothing; any other refusal reports why and writes nothing.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The record key.</param>
    /// <param name="generation">The releasing attempt's generation.</param>
    /// <param name="retention">The retention to extend to, from the database clock.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns><see cref="IdempotentLeaseStatus.Released" /> on success or repeat, or why the release was refused.</returns>
    ValueTask<IdempotentLeaseStatus> ReleaseAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Atomically verifies under the row's update-intent lock that <paramref name="generation" /> still holds a live
    /// lease and replaces the recovery point. Nothing else on the row changes. Throws
    /// <see cref="StaleAdmissionException" /> and writes nothing when the attempt no longer owns the key.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The record key.</param>
    /// <param name="generation">The recording attempt's generation.</param>
    /// <param name="point">The finished step's name.</param>
    /// <param name="state">The step's resume state.</param>
    /// <param name="contract">The state's contract tag.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>A task that completes when the row is written.</returns>
    /// <exception cref="StaleAdmissionException">The attempt no longer owns the key.</exception>
    ValueTask SetRecoveryPointAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        string point,
        ReadOnlyMemory<byte> state,
        string contract,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Extends the lease of the attempt that holds <paramref name="generation" /> to <paramref name="leaseDuration" />
    /// after the database clock, on the provider's own connection and committed before returning. One guarded update
    /// under the row's update-intent lock: it applies only while the record is pending at that generation with a live
    /// lease, and otherwise reports why, writing nothing. A deadlock is retried in a fresh transaction.
    /// </summary>
    /// <param name="key">The record key.</param>
    /// <param name="generation">The renewing attempt's generation.</param>
    /// <param name="leaseDuration">The lease's new time to live, from the database clock.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The renewal's result.</returns>
    ValueTask<IdempotentLeaseRenewal> RenewAsync(
        IdempotencyRecordKey key,
        long generation,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads <paramref name="key" />'s status on the provider's own connection, without the row lock or the unit of
    /// work every other verb takes: no <c>FOR UPDATE</c>/<c>UPDLOCK</c>, so it never queues for the row lock a
    /// concurrent admission, fence, completion, or release holds the way <see cref="LockAsync" /> would. A provider
    /// whose plain reads take shared locks can still wait behind an uncommitted write: SQL Server with
    /// <c>READ_COMMITTED_SNAPSHOT</c> off waits, up to the command timeout, until the writing transaction ends.
    /// </summary>
    /// <param name="key">The record key.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>
    /// <see cref="IdempotencyPeekStatus.Absent" /> when the row does not exist or its <c>retention_until</c> is at or
    /// before the database clock and no live lease holds it; <see cref="IdempotencyPeekStatus.Completed" /> for a
    /// completed row; <see cref="IdempotencyPeekStatus.Pending" /> for a pending row whose generation holds a lease
    /// that ends after the database clock (even past retention); otherwise <see cref="IdempotencyPeekStatus.Released" />.
    /// </returns>
    ValueTask<IdempotencyPeekStatus> PeekAsync(IdempotencyRecordKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads <paramref name="key" />'s stored result on the provider's own connection, with the same lock-free read
    /// <see cref="PeekAsync" /> takes.
    /// </summary>
    /// <param name="key">The record key.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>
    /// The result of a completed record whose <c>retention_until</c> is after the database clock; otherwise
    /// <see langword="null" />.
    /// </returns>
    ValueTask<IdempotentResult?> GetResultAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads <paramref name="key" />'s metadata with the same lock-free read <see cref="PeekAsync" /> takes, and returns
    /// the result and recovery state only as sizes and contracts, never their bytes. A relational store measures the
    /// sizes in SQL, so the bytes never leave the database. A store that keeps the whole record in one value (the
    /// cache provider) reads and deserializes that value, payload included, and discards the bytes before it returns.
    /// </summary>
    /// <param name="key">The record key.</param>
    /// <param name="cancellationToken">Token used to cancel the store call.</param>
    /// <returns>
    /// The record's snapshot, judged against the store clock read with the record; <see langword="null" /> when the
    /// record does not exist, or its <c>retention_until</c> is at or before that clock and no live lease holds it. A
    /// record whose live attempt outlasts its retention is still returned, as <see cref="IdempotencyPeekStatus.Pending" />.
    /// </returns>
    ValueTask<IdempotencyRecordSnapshot?> InspectAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets what the store says about itself: its provider, where its records live, and whether it purges.</summary>
    IdempotencyStoreInfo Info { get; }

    /// <summary>
    /// Deletes, on the provider's own connection and committed before returning, at most <paramref name="limit" />
    /// records whose <c>retention_until</c> is at least <paramref name="olderThan" /> before the database clock and
    /// whose lease, if any, is no longer live. A record another transaction holds is skipped for a later purge rather
    /// than waited on.
    /// </summary>
    /// <remarks>
    /// A pending record whose attempt renewed its lease past the retention is kept until that lease expires, so a live
    /// attempt never loses the record it will complete. Generations come from the store-wide sequence, so a key
    /// admitted again after its record was purged still gets a generation above every earlier attempt's, and a zombie
    /// attempt of the purged record can never match it.
    /// </remarks>
    /// <param name="olderThan">How long past its retention a record must be before it is deleted; zero or more.</param>
    /// <param name="limit">The most rows this call deletes; positive.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The number of rows deleted.</returns>
    ValueTask<int> PurgeAsync(TimeSpan olderThan, int limit, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically verifies under the row's update-intent lock that <paramref name="generation" /> still holds a live
    /// lease and associates <paramref name="tags" /> with the record idempotently. Throws
    /// <see cref="StaleAdmissionException" /> and writes nothing when the attempt no longer owns the key.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The record key.</param>
    /// <param name="generation">The tagging attempt's generation.</param>
    /// <param name="tags">The validated, deduplicated non-empty tags to associate with the record.</param>
    /// <param name="cancellationToken">Token used to cancel the store commands.</param>
    /// <returns>A task that completes when the tags are written.</returns>
    /// <exception cref="StaleAdmissionException">The attempt no longer owns the key.</exception>
    ValueTask AddTagsAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Replaces the stored result and contract of <paramref name="key" />'s settled record inside
    /// <paramref name="unitOfWork" />'s transaction, keeping its fingerprint, lease state, generation, and retention
    /// intact. Writes nothing and returns <see langword="false" /> when no record exists, the record is not settled,
    /// or <paramref name="expectedContract" /> is specified and does not match the stored contract.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The record key.</param>
    /// <param name="result">The replacement result bytes.</param>
    /// <param name="contract">The replacement contract tag.</param>
    /// <param name="expectedContract">
    /// When specified, replaces the record only if its stored contract matches; <see langword="null" /> matches any
    /// contract.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the store commands.</param>
    /// <returns><see langword="true" /> when a settled record was updated; otherwise <see langword="false" />.</returns>
    ValueTask<bool> ReplaceResultAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        ReadOnlyMemory<byte> result,
        string contract,
        string? expectedContract,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Replaces the stored result and contract of every settled record in <paramref name="tenantId" /> carrying
    /// <paramref name="tag" /> inside <paramref name="unitOfWork" />'s transaction, keeping each record's fingerprint,
    /// lease state, generation, and retention intact. When <paramref name="expectedContract" /> is specified, only
    /// settled records stored under that contract are updated.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="tenantId">The normalized tenant id (<see cref="string.Empty" /> for the host scope).</param>
    /// <param name="tag">The validated tag to match.</param>
    /// <param name="result">The replacement result bytes.</param>
    /// <param name="contract">The replacement contract tag.</param>
    /// <param name="expectedContract">
    /// When specified, replaces only settled records stored under this contract; <see langword="null" /> matches any
    /// contract.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the store commands.</param>
    /// <returns>The number of settled records whose result was replaced.</returns>
    ValueTask<int> ReplaceResultsByTagAsync(
        IUnitOfWork unitOfWork,
        string tenantId,
        string tag,
        ReadOnlyMemory<byte> result,
        string contract,
        string? expectedContract,
        CancellationToken cancellationToken
    );
}
