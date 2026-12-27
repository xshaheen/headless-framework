// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using System.Data.Common;
using Headless.UnitOfWork;

namespace Headless.Fencing;

/// <summary>
/// The provider seam behind fenced leases: each verb is one decision on one clock snapshot of the store, run either
/// on the provider's own connection (autonomous) or inside a unit of work (enlisted).
/// </summary>
/// <remarks>
/// <para>
/// Lease state is active, settled, released, abandoned, or revoked; "expired" is never stored. It means active with an
/// expiry at or before the database's clock, read inside the statement that decides. A generation is drawn from one
/// store-wide sequence only after the grant holds the lease row's lock, so every grant's generation is above every
/// earlier one for that key, including after the row was purged.
/// </para>
/// <para>
/// Each row also carries the last progress a successful renewal recorded and a takeover count. A takeover grant and a
/// sweep's abandonment each add one to the count and keep the progress; a grant over an abandoned row keeps both
/// without adding; a settlement, release, or revocation clears both. A grant that acquires the lease returns the row's
/// count and, unless the row was settled, released, or revoked, its progress; a held grant returns the holder's count
/// and no progress.
/// </para>
/// <para>
/// A row also carries the holder of the grant that issued its generation. Every grant that acquires the lease writes it
/// from its options, or clears it when the options carry none; settlement, release, abandonment, and revocation keep
/// it. A grant whose holder equals (ordinally) the stored holder of an active row the database clock still sees as
/// unexpired returns that row's lease as granted, with its expiry, count, and progress, and writes nothing; the
/// decision is made while the grant holds the row's lock.
/// </para>
/// <para>
/// Autonomous verbs commit before returning; a relational provider opens its own connection at READ COMMITTED and
/// retries a transient fault raised before its commit. Enlisted verbs run inside the unit (a relational provider on its connection and
/// transaction), never commit, and never retry. Argument, tenant, duration, and unit-state checks happen before a call
/// reaches the store, and every enlisted call is preceded by <see cref="ValidateEnlistment" />, which decides what kind
/// of unit the provider can write through. A provider package registers the implementation; application code never
/// calls it.
/// </para>
/// </remarks>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public interface ILeaseStore
{
    /// <summary>
    /// Begins an owned unit of work the enlisted verbs accept (for a relational provider, on a new connection to its
    /// configured database), so a sweep can claim a lease and run its handler in one unit the sweep commits.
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

    /// <summary>Grants the lease on the provider's own connection and commits before returning.</summary>
    /// <param name="key">The lease key.</param>
    /// <param name="duration">The lease's time to live from the database's clock.</param>
    /// <param name="options">
    /// Whether an expired active lease is taken over or reported as expired, and the holder to store; already
    /// validated.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The grant's result.</returns>
    ValueTask<LeaseGrantResult> GrantAsync(
        LeaseKey key,
        TimeSpan duration,
        LeaseGrantOptions options,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Grants the lease inside <paramref name="unitOfWork" />, without committing. The row stays locked
    /// until that transaction ends.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The lease key.</param>
    /// <param name="duration">The lease's time to live from the database's clock.</param>
    /// <param name="options">
    /// Whether an expired active lease is taken over or reported as expired, and the holder to store; already
    /// validated.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The grant's result.</returns>
    ValueTask<LeaseGrantResult> GrantEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        TimeSpan duration,
        LeaseGrantOptions options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Renews the lease on the provider's own connection and commits before returning.</summary>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="duration">The new time to live from the database's clock.</param>
    /// <param name="progress">
    /// Progress to store in the same guarded write as the new expiry, only when the renewal succeeds;
    /// <see langword="null" /> leaves the stored progress as it is. Already checked against the size limits.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The renewal's result; an absent row is <see cref="LeaseRenewalStatus.Stale" />.</returns>
    ValueTask<LeaseRenewalResult> RenewAsync(
        LeaseKey key,
        long generation,
        TimeSpan duration,
        LeaseProgress? progress,
        CancellationToken cancellationToken = default
    );

    /// <summary>Renews the lease inside <paramref name="unitOfWork" />, without committing.</summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="duration">The new time to live from the database's clock.</param>
    /// <param name="progress">The same as for <see cref="RenewAsync" />.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The renewal's result; an absent row is <see cref="LeaseRenewalStatus.Stale" />.</returns>
    ValueTask<LeaseRenewalResult> RenewEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        TimeSpan duration,
        LeaseProgress? progress,
        CancellationToken cancellationToken = default
    );

    /// <summary>Settles the lease on the provider's own connection and commits before returning.</summary>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>
    /// <see cref="LeaseSettlementStatus.Settled" /> when the lease settled now or was already settled at this
    /// generation; otherwise the refusal. An absent row is <see cref="LeaseSettlementStatus.Stale" />.
    /// </returns>
    ValueTask<LeaseSettlementStatus> SettleAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    );

    /// <summary>Settles the lease inside <paramref name="unitOfWork" />, without committing.</summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The same outcomes as <see cref="SettleAsync" />.</returns>
    ValueTask<LeaseSettlementStatus> SettleEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    );

    /// <summary>Releases the lease on the provider's own connection and commits before returning.</summary>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>
    /// <see cref="LeaseSettlementStatus.Released" /> when the lease was released now or already released at this
    /// generation; otherwise the refusal. An absent row is <see cref="LeaseSettlementStatus.Stale" />.
    /// </returns>
    ValueTask<LeaseSettlementStatus> ReleaseAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    );

    /// <summary>Releases the lease inside <paramref name="unitOfWork" />, without committing.</summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The same outcomes as <see cref="ReleaseAsync" />.</returns>
    ValueTask<LeaseSettlementStatus> ReleaseEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads the lease row inside <paramref name="unitOfWork" /> with an update-intent lock that holds
    /// until the transaction ends, and reports whether <paramref name="generation" /> is current, active, and
    /// unexpired. A shared lock is not enough: a waiting grant would take the update lock first, and the fencing
    /// transaction's own later settle would deadlock against it.
    /// </summary>
    /// <param name="unitOfWork">The unit of work, already accepted by <see cref="ValidateEnlistment" />.</param>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>What the read found; an absent row is <see cref="LeaseFenceStatus.Stale" />.</returns>
    ValueTask<LeaseFenceStatus> FenceEnlistedAsync(
        IUnitOfWork unitOfWork,
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads, on the provider's own connection and without a row lock, whether <paramref name="generation" /> is
    /// current, active, and unexpired by the database clock.
    /// </summary>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>What the read found; an absent row is <see cref="LeaseFenceStatus.Stale" />.</returns>
    ValueTask<LeaseFenceStatus> GetStatusAsync(
        LeaseKey key,
        long generation,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads the same answer as <see cref="GetStatusAsync(LeaseKey, long, CancellationToken)" /> as one statement on
    /// the caller's <paramref name="connection" />, opening it for the read when it is closed. It never retries, and a
    /// provider without a database ignores the connection and the transaction.
    /// </summary>
    /// <param name="key">The lease key.</param>
    /// <param name="generation">The caller's generation.</param>
    /// <param name="connection">The caller's connection to the lease database.</param>
    /// <param name="transaction">The connection's open transaction, or <see langword="null" />.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>What the read found; an absent row is <see cref="LeaseFenceStatus.Stale" />.</returns>
    /// <exception cref="InvalidOperationException">
    /// The connection is not the provider's type or reaches another database, or the transaction is not bound to it.
    /// </exception>
    ValueTask<LeaseFenceStatus> GetStatusAsync(
        LeaseKey key,
        long generation,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads, on the provider's own connection and without a row lock, the attempt the row of <paramref name="key" />
    /// holds: its generation, its state by the database clock, its expiry, takeover count, and holder.
    /// </summary>
    /// <param name="key">The lease key.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The row's attempt, or <see langword="null" /> when the key has no row.</returns>
    ValueTask<LeaseSnapshot?> GetCurrentAsync(LeaseKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the same answer as <see cref="GetCurrentAsync(LeaseKey, CancellationToken)" /> as one statement on the
    /// caller's <paramref name="connection" />, opening it for the read when it is closed. It never retries, and a
    /// provider without a database ignores the connection and the transaction.
    /// </summary>
    /// <param name="key">The lease key.</param>
    /// <param name="connection">The caller's connection to the lease database.</param>
    /// <param name="transaction">The connection's open transaction, or <see langword="null" />.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The row's attempt, or <see langword="null" /> when the key has no row.</returns>
    /// <exception cref="InvalidOperationException">
    /// The connection is not the provider's type or reaches another database, or the transaction is not bound to it.
    /// </exception>
    ValueTask<LeaseSnapshot?> GetCurrentAsync(
        LeaseKey key,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Ends the active attempt of <paramref name="key" />, live or expired, as revoked on the provider's own
    /// connection and commits before returning. It is one transition fenced on the row being active; like a release
    /// it clears the progress and takeover count, and it keeps the holder.
    /// </summary>
    /// <param name="key">The lease key.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The attempt it ended, or <see langword="null" /> when the row is absent or not active.</returns>
    ValueTask<FencedLease?> RevokeAsync(LeaseKey key, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims one expired, active lease of <paramref name="kind" /> inside <paramref name="unitOfWork" />,
    /// skipping rows another transaction has locked, and marks it abandoned in the same statement. Leases are visited
    /// in <c>(expires_at, tenant_id, resource)</c> order, strictly after <paramref name="after" />.
    /// </summary>
    /// <param name="unitOfWork">
    /// An owned unit from <see cref="BeginOwnedUnitAsync" />, or a caller's unit already accepted by
    /// <see cref="ValidateEnlistment" />.
    /// </param>
    /// <param name="kind">The lease kind to sweep.</param>
    /// <param name="after">
    /// The last lease this sweep call visited, or <see langword="null" /> to start from the earliest expiry. Its
    /// <see langword="null" /> tenant is the host scope's stored empty tenant.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>
    /// The claimed lease with its takeover count after the abandonment and its last progress, or
    /// <see langword="null" /> when none is left after the cursor.
    /// </returns>
    ValueTask<ExpiredLease?> ClaimExpiredEnlistedAsync(
        IUnitOfWork unitOfWork,
        string kind,
        ExpiredLease? after,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes, in bounded batches on the provider's own connection, the settled, released, abandoned, and revoked
    /// leases of <paramref name="kind" /> that ended at least <paramref name="olderThan" /> before the database's clock.
    /// Callers enforcing a per-run batch or duration cap drive <see cref="PurgeBatchAsync" /> directly.
    /// </summary>
    /// <param name="kind">The lease kind to purge.</param>
    /// <param name="olderThan">How long a lease must have been over before it is deleted.</param>
    /// <param name="cancellationToken">Token used to cancel the database calls.</param>
    /// <returns>The number of rows deleted.</returns>
    ValueTask<int> PurgeAsync(string kind, TimeSpan olderThan, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes at most <paramref name="batchSize" /> settled, released, abandoned, and revoked leases of
    /// <paramref name="kind" /> that ended at least <paramref name="olderThan" /> before the store's clock in a single
    /// transaction.
    /// </summary>
    /// <param name="kind">The lease kind to purge.</param>
    /// <param name="olderThan">How long a lease must have been over before it is deleted; zero or more.</param>
    /// <param name="batchSize">The maximum number of rows deleted in this batch; positive.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The number of rows deleted in this batch.</returns>
    ValueTask<int> PurgeBatchAsync(
        string kind,
        TimeSpan olderThan,
        int batchSize,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads, on the provider's own connection and without a row lock or transaction, at most
    /// <paramref name="limit" /> leases <paramref name="filter" /> matches, in <c>(tenant_id, kind, resource)</c>
    /// ordinal order, strictly after <paramref name="after" />. Expiry is judged by one read of the store's clock.
    /// </summary>
    /// <param name="filter">The leases to read; already validated.</param>
    /// <param name="after">The stored key of the last lease an earlier call returned, or <see langword="null" />.</param>
    /// <param name="limit">The most leases to return; positive.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The leases, in key order, none carrying progress bytes.</returns>
    ValueTask<IReadOnlyList<LeaseSnapshot>> ListAsync(
        LeaseListFilter filter,
        LeaseKey? after,
        int limit,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Counts, in one statement on the provider's own connection, the live, expired, and ended leases
    /// <paramref name="filter" /> matches, each stopping at <paramref name="cap" />.
    /// </summary>
    /// <param name="filter">The leases to count; already validated. Its state keeps only that state's count.</param>
    /// <param name="cap">The cap of each count; positive and below <see cref="int.MaxValue" />.</param>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The capped counts.</returns>
    ValueTask<FencedLeaseCounts> CountAsync(
        LeaseListFilter filter,
        int cap,
        CancellationToken cancellationToken = default
    );

    /// <summary>Reads every distinct lease kind with at least one row, in ordinal order.</summary>
    /// <param name="cancellationToken">Token used to cancel the database call.</param>
    /// <returns>The kinds.</returns>
    ValueTask<IReadOnlyList<string>> ListKindsAsync(CancellationToken cancellationToken = default);
}
