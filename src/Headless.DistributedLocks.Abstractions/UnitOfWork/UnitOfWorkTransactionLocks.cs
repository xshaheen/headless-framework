// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.DistributedLocks;

/// <summary>
/// One unit-of-work handle bound to the transaction-lock feature, returned by <c>unit.TransactionLocks</c>. A lock
/// taken through it lives inside that unit's transaction and is released when the unit completes or rolls back.
/// </summary>
/// <remarks>
/// <para>
/// One binding per unit, created on the first read of <c>unit.TransactionLocks</c> and kept as unit-local state;
/// it owns nothing to dispose. The handle's liveness is checked when a lock runs, so a binding retained past the
/// unit's completion throws on its next call.
/// </para>
/// <para>
/// Exclusive (<c>Acquire*</c>) and shared (<c>AcquireShared*</c>) locks address the same key space, so a shared lock
/// and an exclusive lock on the same logical name contend, while concurrent shared holders coexist.
/// </para>
/// <para>
/// The <c>AcquireAll</c> forms take several resources in one call, uniformly exclusive, uniformly shared
/// (<c>AcquireAllShared*</c>), or mixed via <see cref="DistributedReadWriteLockRequest" />. The set is deduplicated
/// (with <see cref="DistributedLockMode.Write" /> subsuming <see cref="DistributedLockMode.Read" />) and acquired in
/// ordinal order of resource name, so two callers locking overlapping sets cannot deadlock on each other however each
/// listed them; one wait budget covers the whole set; and the set is all-or-nothing, so a failed call holds none of
/// the locks it took. Pass the complete set — shared and exclusive together — in one call: two calls in sequence are
/// two sets, and their order is the caller's.
/// </para>
/// <para>
/// A <c>TryAcquire</c> form answers contention with <see langword="null" />, the shape for a bounded wait that
/// refuses the request (for example 500 ms, then a 409). An <c>Acquire</c> form throws
/// <see cref="LockAcquisitionTimeoutException" />, the shape for a wait whose expiry fails the operation (for example
/// 5 seconds, then a 503 with <c>Retry-After</c>). The synchronous forms serve callers that cannot await, such as an
/// EF Core <c>SavingChanges</c> interceptor, and block the calling thread for up to the wait.
/// </para>
/// </remarks>
public sealed class UnitOfWorkTransactionLocks
{
    // One default on every provider, so a caller moving between engines keeps one wait budget; it matches the
    // static helpers and the session-scoped providers.
    private static readonly TimeSpan _DefaultAcquireTimeout = TimeSpan.FromSeconds(30);

    private readonly IUnitOfWorkTransactionLocks _locks;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkTransactionLocks(IUnitOfWorkTransactionLocks locks, IUnitOfWork unitOfWork)
    {
        _locks = locks;
        _unitOfWork = unitOfWork;
    }

    /// <summary>
    /// Acquires an exclusive transaction-scoped lock on <paramref name="resource" /> inside the bound unit's
    /// transaction, waiting up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resource">The logical resource name, such as one from <see cref="LockKey{TKey}.GetResource" />.</param>
    /// <param name="acquireTimeout">
    /// How long the engine waits for a contended lock. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The held lock.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">The lock was still held by another session when the wait elapsed.</exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the lock was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<TransactionLockHandle> AcquireAsync(
        string resource,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _AcquireSingleAsync(resource, DistributedLockMode.Write, acquireTimeout, cancellationToken);

    /// <summary>
    /// Attempts to acquire an exclusive transaction-scoped lock on <paramref name="resource" /> inside the bound
    /// unit's transaction, waiting up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resource">The logical resource name, such as one from <see cref="LockKey{TKey}.GetResource" />.</param>
    /// <param name="acquireTimeout">
    /// How long the engine waits for a contended lock. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are
    /// one attempt; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The held lock, or <see langword="null" /> when another session still held it as the wait elapsed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the lock was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<TransactionLockHandle?> TryAcquireAsync(
        string resource,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _TryAcquireSingleAsync(resource, DistributedLockMode.Write, acquireTimeout, cancellationToken);

    /// <summary>
    /// Acquires a shared (read) transaction-scoped lock on <paramref name="resource" /> inside the bound unit's
    /// transaction, waiting up to <paramref name="acquireTimeout" />. Concurrent shared holders coexist; exclusive
    /// acquirers wait until every shared holder ends.
    /// </summary>
    /// <param name="resource">The logical resource name, such as one from <see cref="LockKey{TKey}.GetResource" />.</param>
    /// <param name="acquireTimeout">
    /// How long the engine waits for a contended lock. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The held lock.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">An exclusive lock was still held by another session when the wait elapsed.</exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the lock was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold the lock;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<TransactionLockHandle> AcquireSharedAsync(
        string resource,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _AcquireSingleAsync(resource, DistributedLockMode.Read, acquireTimeout, cancellationToken);

    /// <summary>
    /// Attempts to acquire a shared (read) transaction-scoped lock on <paramref name="resource" /> inside the bound
    /// unit's transaction, waiting up to <paramref name="acquireTimeout" />. Concurrent shared holders coexist;
    /// exclusive holders block this acquire.
    /// </summary>
    /// <param name="resource">The logical resource name, such as one from <see cref="LockKey{TKey}.GetResource" />.</param>
    /// <param name="acquireTimeout">
    /// How long the engine waits for a contended lock. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are
    /// one attempt; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database command.</param>
    /// <returns>The held lock, or <see langword="null" /> when another session held an exclusive lock as the wait elapsed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the lock was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold the lock;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<TransactionLockHandle?> TryAcquireSharedAsync(
        string resource,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _TryAcquireSingleAsync(resource, DistributedLockMode.Read, acquireTimeout, cancellationToken);

    /// <summary>
    /// Acquires an exclusive transaction-scoped lock on every distinct resource in <paramref name="resources" />,
    /// in ordinal order and under one wait budget, inside the bound unit's transaction.
    /// </summary>
    /// <param name="resources">
    /// The logical resource names. The sequence is enumerated once, deduplicated, and ordinal-sorted.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt per
    /// resource.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>One held lock per distinct resource, in acquisition (ordinal) order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resources" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resources" /> is empty or contains a <see langword="null" />, empty, or whitespace name.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">
    /// One of the resources was still held by another session when the budget ran out; none of the set's new locks
    /// remain held. For a set of two or more, <see cref="LockAcquisitionTimeoutException.Resource" /> carries the
    /// joined canonical set (for example <c>"a+b"</c>), not the resource that blocked; it is diagnostic only.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the set was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<IReadOnlyList<TransactionLockHandle>> AcquireAllAsync(
        IEnumerable<string> resources,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _AcquireSetAsync(_Canonicalize(resources, DistributedLockMode.Write), acquireTimeout, cancellationToken);

    /// <summary>
    /// Attempts to acquire an exclusive transaction-scoped lock on every distinct resource in
    /// <paramref name="resources" />, in ordinal order and under one wait budget, inside the bound unit's transaction.
    /// </summary>
    /// <param name="resources">
    /// The logical resource names. The sequence is enumerated once, deduplicated, and ordinal-sorted.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are one attempt per
    /// resource; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>
    /// One held lock per distinct resource, in acquisition (ordinal) order; or <see langword="null" /> when another
    /// session still held one of them as the budget ran out, in which case none of the set's new locks remain held.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="resources" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resources" /> is empty or contains a <see langword="null" />, empty, or whitespace name.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the set was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<IReadOnlyList<TransactionLockHandle>?> TryAcquireAllAsync(
        IEnumerable<string> resources,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _TryAcquireSetAsync(_Canonicalize(resources, DistributedLockMode.Write), acquireTimeout, cancellationToken);

    /// <summary>
    /// Acquires a shared (read) transaction-scoped lock on every distinct resource in <paramref name="resources" />,
    /// in ordinal order and under one wait budget, inside the bound unit's transaction.
    /// </summary>
    /// <param name="resources">
    /// The logical resource names. The sequence is enumerated once, deduplicated, and ordinal-sorted.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt per
    /// resource.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>One held lock per distinct resource, in acquisition (ordinal) order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resources" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resources" /> is empty or contains a <see langword="null" />, empty, or whitespace name.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">
    /// One of the resources was still held exclusively by another session when the budget ran out; none of the set's
    /// new locks remain held. For a set of two or more, <see cref="LockAcquisitionTimeoutException.Resource" />
    /// carries the joined canonical set (for example <c>"r:a+r:b"</c>), which is diagnostic only.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the set was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<IReadOnlyList<TransactionLockHandle>> AcquireAllSharedAsync(
        IEnumerable<string> resources,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _AcquireSetAsync(_Canonicalize(resources, DistributedLockMode.Read), acquireTimeout, cancellationToken);

    /// <summary>
    /// Attempts to acquire a shared (read) transaction-scoped lock on every distinct resource in
    /// <paramref name="resources" />, in ordinal order and under one wait budget, inside the bound unit's transaction.
    /// </summary>
    /// <param name="resources">
    /// The logical resource names. The sequence is enumerated once, deduplicated, and ordinal-sorted.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are one attempt per
    /// resource; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>
    /// One held lock per distinct resource, in acquisition (ordinal) order; or <see langword="null" /> when another
    /// session still held an exclusive lock on one of them as the budget ran out, in which case none of the set's new
    /// locks remain held.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="resources" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resources" /> is empty or contains a <see langword="null" />, empty, or whitespace name.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the set was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<IReadOnlyList<TransactionLockHandle>?> TryAcquireAllSharedAsync(
        IEnumerable<string> resources,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _TryAcquireSetAsync(_Canonicalize(resources, DistributedLockMode.Read), acquireTimeout, cancellationToken);

    /// <summary>
    /// Acquires a transaction-scoped lock on every distinct resource in <paramref name="requests" />, mixing shared
    /// (<see cref="DistributedLockMode.Read" />) and exclusive (<see cref="DistributedLockMode.Write" />) modes, in
    /// ordinal resource order and under one wait budget, inside the bound unit's transaction.
    /// </summary>
    /// <param name="requests">
    /// The logical resource requests. The sequence is enumerated once, deduplicated (with
    /// <see cref="DistributedLockMode.Write" /> winning over <see cref="DistributedLockMode.Read" /> for the same
    /// resource), and sorted ordinally by resource name.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt per
    /// resource.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>One held lock per distinct resource, in acquisition (ordinal) order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="requests" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="requests" /> is empty, contains a <see langword="null" /> entry, contains an entry with a
    /// <see langword="null" />, empty, or whitespace resource name, or contains an entry whose
    /// <see cref="DistributedReadWriteLockRequest.Mode" /> is <see cref="DistributedLockMode.None" /> or undefined.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">
    /// One of the resources was still held in a conflicting mode by another session when the budget ran out; none of
    /// the set's new locks remain held. For a set of two or more, <see cref="LockAcquisitionTimeoutException.Resource" />
    /// carries the joined canonical set (for example <c>"r:a+w:b"</c>, or <c>"a+b"</c> when every entry is exclusive),
    /// which is diagnostic only.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the set was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<IReadOnlyList<TransactionLockHandle>> AcquireAllAsync(
        IEnumerable<DistributedReadWriteLockRequest> requests,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _AcquireSetAsync(_Canonicalize(requests), acquireTimeout, cancellationToken);

    /// <summary>
    /// Attempts to acquire a transaction-scoped lock on every distinct resource in <paramref name="requests" />,
    /// mixing shared (<see cref="DistributedLockMode.Read" />) and exclusive (<see cref="DistributedLockMode.Write" />)
    /// modes, in ordinal resource order and under one wait budget, inside the bound unit's transaction.
    /// </summary>
    /// <param name="requests">
    /// The logical resource requests. The sequence is enumerated once, deduplicated (with
    /// <see cref="DistributedLockMode.Write" /> winning over <see cref="DistributedLockMode.Read" /> for the same
    /// resource), and sorted ordinally by resource name.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are one attempt per
    /// resource; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <param name="cancellationToken">Token used to cancel the database commands.</param>
    /// <returns>
    /// One held lock per distinct resource, in acquisition (ordinal) order; or <see langword="null" /> when another
    /// session still held one of them in a conflicting mode as the budget ran out, in which case none of the set's new
    /// locks remain held.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="requests" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="requests" /> is empty, contains a <see langword="null" /> entry, contains an entry with a
    /// <see langword="null" />, empty, or whitespace resource name, or contains an entry whose
    /// <see cref="DistributedReadWriteLockRequest.Mode" /> is <see cref="DistributedLockMode.None" /> or undefined.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> fired before the set was held.</exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public ValueTask<IReadOnlyList<TransactionLockHandle>?> TryAcquireAllAsync(
        IEnumerable<DistributedReadWriteLockRequest> requests,
        TimeSpan? acquireTimeout = null,
        CancellationToken cancellationToken = default
    ) => _TryAcquireSetAsync(_Canonicalize(requests), acquireTimeout, cancellationToken);

    /// <summary>
    /// Synchronous form of <see cref="AcquireAsync" /> for callers that cannot await, such as an EF Core
    /// <c>SavingChanges</c> interceptor. Blocks the calling thread for up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resource">The logical resource name, such as one from <see cref="LockKey{TKey}.GetResource" />.</param>
    /// <param name="acquireTimeout">
    /// How long the engine waits for a contended lock. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt.
    /// </param>
    /// <returns>The held lock.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">The lock was still held by another session when the wait elapsed.</exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public TransactionLockHandle Acquire(string resource, TimeSpan? acquireTimeout = null) =>
        _AcquireSingle(resource, DistributedLockMode.Write, acquireTimeout);

    /// <summary>
    /// Synchronous form of <see cref="TryAcquireAsync" /> for callers that cannot await, such as an EF Core
    /// <c>SavingChanges</c> interceptor. Blocks the calling thread for up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resource">The logical resource name, such as one from <see cref="LockKey{TKey}.GetResource" />.</param>
    /// <param name="acquireTimeout">
    /// How long the engine waits for a contended lock. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are
    /// one attempt; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <returns>The held lock, or <see langword="null" /> when another session still held it as the wait elapsed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public TransactionLockHandle? TryAcquire(string resource, TimeSpan? acquireTimeout = null) =>
        _TryAcquireSingle(resource, DistributedLockMode.Write, acquireTimeout);

    /// <summary>
    /// Synchronous form of <see cref="AcquireSharedAsync" /> for callers that cannot await, such as an EF Core
    /// <c>SavingChanges</c> interceptor. Blocks the calling thread for up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resource">The logical resource name, such as one from <see cref="LockKey{TKey}.GetResource" />.</param>
    /// <param name="acquireTimeout">
    /// How long the engine waits for a contended lock. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt.
    /// </param>
    /// <returns>The held lock.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">An exclusive lock was still held by another session when the wait elapsed.</exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold the lock;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public TransactionLockHandle AcquireShared(string resource, TimeSpan? acquireTimeout = null) =>
        _AcquireSingle(resource, DistributedLockMode.Read, acquireTimeout);

    /// <summary>
    /// Synchronous form of <see cref="TryAcquireSharedAsync" /> for callers that cannot await, such as an EF Core
    /// <c>SavingChanges</c> interceptor. Blocks the calling thread for up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resource">The logical resource name, such as one from <see cref="LockKey{TKey}.GetResource" />.</param>
    /// <param name="acquireTimeout">
    /// How long the engine waits for a contended lock. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are
    /// one attempt; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <returns>The held lock, or <see langword="null" /> when another session held an exclusive lock as the wait elapsed.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resource" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="resource" /> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold the lock;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public TransactionLockHandle? TryAcquireShared(string resource, TimeSpan? acquireTimeout = null) =>
        _TryAcquireSingle(resource, DistributedLockMode.Read, acquireTimeout);

    /// <summary>
    /// Synchronous form of <see cref="AcquireAllAsync(IEnumerable{string}, TimeSpan?, CancellationToken)" /> for
    /// callers that cannot await, such as an EF Core <c>SavingChanges</c> interceptor. Blocks the calling thread for
    /// up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resources">
    /// The logical resource names. The sequence is enumerated once, deduplicated, and ordinal-sorted.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt per
    /// resource.
    /// </param>
    /// <returns>One held lock per distinct resource, in acquisition (ordinal) order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resources" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resources" /> is empty or contains a <see langword="null" />, empty, or whitespace name.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">
    /// One of the resources was still held by another session when the budget ran out; none of the set's new locks
    /// remain held.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public IReadOnlyList<TransactionLockHandle> AcquireAll(
        IEnumerable<string> resources,
        TimeSpan? acquireTimeout = null
    ) => _AcquireSet(_Canonicalize(resources, DistributedLockMode.Write), acquireTimeout);

    /// <summary>
    /// Synchronous form of <see cref="TryAcquireAllAsync(IEnumerable{string}, TimeSpan?, CancellationToken)" /> for
    /// callers that cannot await, such as an EF Core <c>SavingChanges</c> interceptor. Blocks the calling thread for
    /// up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resources">
    /// The logical resource names. The sequence is enumerated once, deduplicated, and ordinal-sorted.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are one attempt per
    /// resource; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <returns>
    /// One held lock per distinct resource, in acquisition (ordinal) order; or <see langword="null" /> when another
    /// session still held one of them as the budget ran out.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="resources" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resources" /> is empty or contains a <see langword="null" />, empty, or whitespace name.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public IReadOnlyList<TransactionLockHandle>? TryAcquireAll(
        IEnumerable<string> resources,
        TimeSpan? acquireTimeout = null
    ) => _TryAcquireSet(_Canonicalize(resources, DistributedLockMode.Write), acquireTimeout);

    /// <summary>
    /// Synchronous form of <see cref="AcquireAllSharedAsync" /> for callers that cannot await, such as an EF Core
    /// <c>SavingChanges</c> interceptor. Blocks the calling thread for up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resources">
    /// The logical resource names. The sequence is enumerated once, deduplicated, and ordinal-sorted.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt per
    /// resource.
    /// </param>
    /// <returns>One held lock per distinct resource, in acquisition (ordinal) order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="resources" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resources" /> is empty or contains a <see langword="null" />, empty, or whitespace name.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">
    /// One of the resources was still held exclusively by another session when the budget ran out; none of the set's
    /// new locks remain held.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public IReadOnlyList<TransactionLockHandle> AcquireAllShared(
        IEnumerable<string> resources,
        TimeSpan? acquireTimeout = null
    ) => _AcquireSet(_Canonicalize(resources, DistributedLockMode.Read), acquireTimeout);

    /// <summary>
    /// Synchronous form of <see cref="TryAcquireAllSharedAsync" /> for callers that cannot await, such as an EF Core
    /// <c>SavingChanges</c> interceptor. Blocks the calling thread for up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="resources">
    /// The logical resource names. The sequence is enumerated once, deduplicated, and ordinal-sorted.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are one attempt per
    /// resource; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <returns>
    /// One held lock per distinct resource, in acquisition (ordinal) order; or <see langword="null" /> when another
    /// session still held an exclusive lock on one of them as the budget ran out.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="resources" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="resources" /> is empty or contains a <see langword="null" />, empty, or whitespace name.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public IReadOnlyList<TransactionLockHandle>? TryAcquireAllShared(
        IEnumerable<string> resources,
        TimeSpan? acquireTimeout = null
    ) => _TryAcquireSet(_Canonicalize(resources, DistributedLockMode.Read), acquireTimeout);

    /// <summary>
    /// Synchronous form of
    /// <see cref="AcquireAllAsync(IEnumerable{DistributedReadWriteLockRequest}, TimeSpan?, CancellationToken)" /> for
    /// callers that cannot await, such as an EF Core <c>SavingChanges</c> interceptor. Blocks the calling thread for
    /// up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="requests">
    /// The logical resource requests. The sequence is enumerated once, deduplicated (with
    /// <see cref="DistributedLockMode.Write" /> winning over <see cref="DistributedLockMode.Read" /> for the same
    /// resource), and sorted ordinally by resource name.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> waits up to 30 seconds;
    /// <see cref="Timeout.InfiniteTimeSpan" /> waits without bound; <see cref="TimeSpan.Zero" /> is one attempt per
    /// resource.
    /// </param>
    /// <returns>One held lock per distinct resource, in acquisition (ordinal) order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="requests" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="requests" /> is empty, contains a <see langword="null" /> entry, contains an entry with a
    /// <see langword="null" />, empty, or whitespace resource name, or contains an entry whose
    /// <see cref="DistributedReadWriteLockRequest.Mode" /> is <see cref="DistributedLockMode.None" /> or undefined.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">
    /// One of the resources was still held in a conflicting mode by another session when the budget ran out; none of
    /// the set's new locks remain held.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public IReadOnlyList<TransactionLockHandle> AcquireAll(
        IEnumerable<DistributedReadWriteLockRequest> requests,
        TimeSpan? acquireTimeout = null
    ) => _AcquireSet(_Canonicalize(requests), acquireTimeout);

    /// <summary>
    /// Synchronous form of
    /// <see cref="TryAcquireAllAsync(IEnumerable{DistributedReadWriteLockRequest}, TimeSpan?, CancellationToken)" />
    /// for callers that cannot await, such as an EF Core <c>SavingChanges</c> interceptor. Blocks the calling thread
    /// for up to <paramref name="acquireTimeout" />.
    /// </summary>
    /// <param name="requests">
    /// The logical resource requests. The sequence is enumerated once, deduplicated (with
    /// <see cref="DistributedLockMode.Write" /> winning over <see cref="DistributedLockMode.Read" /> for the same
    /// resource), and sorted ordinally by resource name.
    /// </param>
    /// <param name="acquireTimeout">
    /// The wait budget for the whole set. <see langword="null" /> and <see cref="TimeSpan.Zero" /> are one attempt per
    /// resource; <see cref="Timeout.InfiniteTimeSpan" /> waits without bound.
    /// </param>
    /// <returns>
    /// One held lock per distinct resource, in acquisition (ordinal) order; or <see langword="null" /> when another
    /// session still held one of them in a conflicting mode as the budget ran out.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="requests" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="requests" /> is empty, contains a <see langword="null" /> entry, contains an entry with a
    /// <see langword="null" />, empty, or whitespace resource name, or contains an entry whose
    /// <see cref="DistributedReadWriteLockRequest.Mode" /> is <see cref="DistributedLockMode.None" /> or undefined.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="acquireTimeout" /> is negative (other than <see cref="Timeout.InfiniteTimeSpan" />) or too large.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The bound unit is no longer active, exposes no relational resource, or its transaction belongs to another
    /// provider.
    /// </exception>
    /// <exception cref="LockCleanupFailedException">
    /// The acquire failed and undoing its partial work failed too, so the transaction may still hold part of the set;
    /// roll the unit back.
    /// </exception>
    /// <exception cref="DistributedLockException">
    /// The engine refused the acquire for another lock-specific reason, such as a SQL Server deadlock victim
    /// (<see cref="DistributedLockDeadlockException" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException">The bound handle was disposed.</exception>
    public IReadOnlyList<TransactionLockHandle>? TryAcquireAll(
        IEnumerable<DistributedReadWriteLockRequest> requests,
        TimeSpan? acquireTimeout = null
    ) => _TryAcquireSet(_Canonicalize(requests), acquireTimeout);

    private async ValueTask<TransactionLockHandle> _AcquireSingleAsync(
        string resource,
        DistributedLockMode mode,
        TimeSpan? acquireTimeout,
        CancellationToken cancellationToken
    )
    {
        var requests = _Single(resource, mode);
        var timeout = _ResolveTimeout(acquireTimeout, _DefaultAcquireTimeout);

        return await _locks.TryAcquireAsync(_unitOfWork, requests, timeout, cancellationToken).ConfigureAwait(false)
            ? new TransactionLockHandle(resource)
            : throw _TimedOut(requests, timeout);
    }

    private async ValueTask<TransactionLockHandle?> _TryAcquireSingleAsync(
        string resource,
        DistributedLockMode mode,
        TimeSpan? acquireTimeout,
        CancellationToken cancellationToken
    )
    {
        var requests = _Single(resource, mode);
        var timeout = _ResolveTimeout(acquireTimeout, TimeSpan.Zero);

        return await _locks.TryAcquireAsync(_unitOfWork, requests, timeout, cancellationToken).ConfigureAwait(false)
            ? new TransactionLockHandle(resource)
            : null;
    }

    private TransactionLockHandle _AcquireSingle(string resource, DistributedLockMode mode, TimeSpan? acquireTimeout)
    {
        var requests = _Single(resource, mode);
        var timeout = _ResolveTimeout(acquireTimeout, _DefaultAcquireTimeout);

        return _locks.TryAcquire(_unitOfWork, requests, timeout)
            ? new TransactionLockHandle(resource)
            : throw _TimedOut(requests, timeout);
    }

    private TransactionLockHandle? _TryAcquireSingle(
        string resource,
        DistributedLockMode mode,
        TimeSpan? acquireTimeout
    )
    {
        var requests = _Single(resource, mode);
        var timeout = _ResolveTimeout(acquireTimeout, TimeSpan.Zero);

        return _locks.TryAcquire(_unitOfWork, requests, timeout) ? new TransactionLockHandle(resource) : null;
    }

    private async ValueTask<IReadOnlyList<TransactionLockHandle>> _AcquireSetAsync(
        DistributedReadWriteLockRequest[] canonical,
        TimeSpan? acquireTimeout,
        CancellationToken cancellationToken
    )
    {
        var timeout = _ResolveTimeout(acquireTimeout, _DefaultAcquireTimeout);

        return await _locks.TryAcquireAsync(_unitOfWork, canonical, timeout, cancellationToken).ConfigureAwait(false)
            ? _Handles(canonical)
            : throw _TimedOut(canonical, timeout);
    }

    private async ValueTask<IReadOnlyList<TransactionLockHandle>?> _TryAcquireSetAsync(
        DistributedReadWriteLockRequest[] canonical,
        TimeSpan? acquireTimeout,
        CancellationToken cancellationToken
    )
    {
        var timeout = _ResolveTimeout(acquireTimeout, TimeSpan.Zero);

        return await _locks.TryAcquireAsync(_unitOfWork, canonical, timeout, cancellationToken).ConfigureAwait(false)
            ? _Handles(canonical)
            : null;
    }

    private TransactionLockHandle[] _AcquireSet(DistributedReadWriteLockRequest[] canonical, TimeSpan? acquireTimeout)
    {
        var timeout = _ResolveTimeout(acquireTimeout, _DefaultAcquireTimeout);

        return _locks.TryAcquire(_unitOfWork, canonical, timeout)
            ? _Handles(canonical)
            : throw _TimedOut(canonical, timeout);
    }

    private TransactionLockHandle[]? _TryAcquireSet(
        DistributedReadWriteLockRequest[] canonical,
        TimeSpan? acquireTimeout
    )
    {
        var timeout = _ResolveTimeout(acquireTimeout, TimeSpan.Zero);

        return _locks.TryAcquire(_unitOfWork, canonical, timeout) ? _Handles(canonical) : null;
    }

    private static DistributedReadWriteLockRequest[] _Single(string resource, DistributedLockMode mode)
    {
        Argument.IsNotNullOrWhiteSpace(resource);
        Argument.IsPortableKey(resource);

        return [new DistributedReadWriteLockRequest(resource, mode)];
    }

    // Ordinal identity and ordinal order, exactly as IDistributedLock.AcquireAllAsync canonicalizes, so a session
    // composite and a transaction composite over overlapping names take them in the same order.
    private static DistributedReadWriteLockRequest[] _Canonicalize(
        IEnumerable<string> resources,
        DistributedLockMode mode
    )
    {
        Argument.IsNotNull(resources);

        var materialized = new List<string>();

        foreach (var resource in resources)
        {
            Argument.IsNotNullOrWhiteSpace(resource, paramName: nameof(resources));
            Argument.IsPortableKey(resource, paramName: nameof(resources));
            materialized.Add(resource);
        }

        Argument.IsNotEmpty(materialized, paramName: nameof(resources));

        return
        [
            .. materialized
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Select(resource => new DistributedReadWriteLockRequest(resource, mode)),
        ];
    }

    // Same collapse and ordinal-by-resource rule as IDistributedReadWriteLock.AcquireAllAsync: Write subsumes Read
    // so every resource appears once and overlapping sets always lock in one global order.
    private static DistributedReadWriteLockRequest[] _Canonicalize(
        IEnumerable<DistributedReadWriteLockRequest> requests
    )
    {
        Argument.IsNotNull(requests);

        var collapsed = new Dictionary<string, DistributedLockMode>(StringComparer.Ordinal);

        foreach (var request in requests)
        {
            Argument.IsNotNull(request, paramName: nameof(requests));
            Argument.IsNotNullOrWhiteSpace(request.Resource, paramName: nameof(requests));
            Argument.IsPortableKey(request.Resource, paramName: nameof(requests));
            Argument.IsNotDefault(request.Mode, paramName: nameof(requests));
            Argument.IsInEnum(request.Mode, paramName: nameof(requests));

            var alreadyWrite =
                collapsed.TryGetValue(request.Resource, out var existing) && existing is DistributedLockMode.Write;

            collapsed[request.Resource] = alreadyWrite ? DistributedLockMode.Write : request.Mode;
        }

        Argument.IsNotEmpty(collapsed, paramName: nameof(requests));

        return
        [
            .. collapsed
                .OrderBy(static entry => entry.Key, StringComparer.Ordinal)
                .Select(static entry => new DistributedReadWriteLockRequest(entry.Key, entry.Value)),
        ];
    }

    private static TimeSpan _ResolveTimeout(TimeSpan? acquireTimeout, TimeSpan defaultTimeout)
    {
        var timeout = acquireTimeout ?? defaultTimeout;

        if (timeout != Timeout.InfiniteTimeSpan)
        {
            Argument.IsPositiveOrZero(timeout, paramName: nameof(acquireTimeout));
            Argument.IsLessThan(timeout.TotalMilliseconds, int.MaxValue, paramName: nameof(acquireTimeout));
        }

        return timeout;
    }

    private static TransactionLockHandle[] _Handles(DistributedReadWriteLockRequest[] canonical)
    {
        var handles = new TransactionLockHandle[canonical.Length];

        for (var i = 0; i < canonical.Length; i++)
        {
            handles[i] = new TransactionLockHandle(canonical[i].Resource);
        }

        return handles;
    }

    private static LockAcquisitionTimeoutException _TimedOut(
        DistributedReadWriteLockRequest[] canonical,
        TimeSpan timeout
    )
    {
        // A set of one identifies itself by its own name; the joined form exists in no backend and is diagnostic only.
        var resource =
            canonical.Length == 1 ? canonical[0].Resource
            : canonical.Any(static request => request.Mode is DistributedLockMode.Read)
                ? string.Join(
                    '+',
                    canonical.Select(static request =>
                        (request.Mode is DistributedLockMode.Write ? "w:" : "r:") + request.Resource
                    )
                )
            : string.Join('+', canonical.Select(static request => request.Resource));

        return timeout == TimeSpan.Zero
            ? LockAcquisitionTimeoutException.ForTryOnceContention(resource)
            : new LockAcquisitionTimeoutException(resource);
    }
}
