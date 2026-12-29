// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;
using Nito.AsyncEx;

namespace Headless.DistributedLocks;

/// <summary>
/// Public-facing handle for a connection-scoped advisory lock. The lock is released only when this handle is disposed
/// (or <see cref="ReleaseAsync"/> is called) — there is no TTL and no GC finalizer safety net: the storage holds a
/// strong reference to the underlying engine handle for its lifetime, so a consumer that abandons this handle without
/// disposing it leaks the backing connection and its advisory lock until the provider itself is disposed. This is the
/// deliberate contract for connection-scoped locks (mirroring <see langword="lock"/>/<see langword="using"/> discipline); the reference
/// engine's finalizer queue was intentionally dropped in favor of requiring explicit disposal. Always dispose the
/// handle (an <c>await using</c> is the intended usage).
/// </summary>
/// <remarks>Initializes a new handle for an acquired connection-scoped lock.</remarks>
/// <param name="handle">The underlying storage handle returned by <see cref="IConnectionScopedLockStorage"/>.</param>
/// <param name="fencingToken">Optional monotonic fencing token issued for this exclusive acquisition; <see langword="null"/> for shared locks or when the storage issues none.</param>
/// <param name="timeWaitedForLock">How long the acquire loop waited before succeeding.</param>
/// <param name="releaseOnDispose">When <see langword="true"/>, <see cref="DisposeAsync"/> calls <see cref="ReleaseAsync"/> automatically.</param>
/// <param name="timeProvider">Clock used to stamp <see cref="AcquiredAt"/>.</param>
/// <param name="release">Callback invoked by <see cref="ReleaseAsync"/> to release the lock in the backing store.</param>
/// <param name="isHeld">
/// Callback that asks the backing store whether it still holds this lock, which also catches an out-of-band release
/// by resource and lease id that this handle never saw.
/// </param>
/// <param name="logger">Logger used to emit release-failure diagnostics.</param>
internal sealed class ConnectionScopedDistributedLockHandle(
    ConnectionScopedLockHandle handle,
    LockFencingToken? fencingToken,
    TimeSpan timeWaitedForLock,
    bool releaseOnDispose,
    TimeProvider timeProvider,
    Func<ConnectionScopedLockHandle, CancellationToken, ValueTask> release,
    Func<ConnectionScopedLockHandle, CancellationToken, ValueTask<bool>> isHeld,
    ILogger logger
) : IDistributedLease
{
    private readonly AsyncLock _gate = new();
    private int _released;
    private int _disposed;

    private ILogger Logger { get; } = logger;

    /// <inheritdoc/>
    public string LeaseId => handle.LeaseId;

    /// <inheritdoc/>
    public LockFencingToken? FencingToken { get; } = fencingToken;

    /// <inheritdoc/>
    public string Resource => handle.Resource;

    /// <summary>
    /// Always zero for connection-scoped locks because <see cref="RenewAsync"/> only confirms ownership (the
    /// lock is held for the connection's lifetime and has no TTL to extend).
    /// </summary>
    public int RenewalCount => 0;

    /// <inheritdoc/>
    public DateTimeOffset AcquiredAt { get; } = timeProvider.GetUtcNow();

    /// <inheritdoc/>
    public TimeSpan TimeWaitedForLock { get; } = timeWaitedForLock;

    /// <summary>
    /// Cancelled when the underlying connection is observed to be lost, signalling that the advisory lock
    /// is no longer held. Returns <see cref="CancellationToken.None"/> when acquire-time monitoring was not enabled.
    /// </summary>
    public CancellationToken LostToken => handle.ConnectionLostToken;

    /// <summary>
    /// <see langword="true"/> when the handle was acquired with connection monitoring enabled
    /// and <see cref="LostToken"/> carries a live cancellable signal.
    /// </summary>
    public bool CanObserveLoss => handle.ConnectionLostToken.CanBeCanceled;

    /// <summary>
    /// Releases the lock. Idempotent — only the first call invokes the release callback; subsequent calls
    /// return immediately. Thread-safe: concurrent callers are serialized by an internal <c>AsyncLock</c>.
    /// </summary>
    public async Task ReleaseAsync()
    {
        if (Volatile.Read(ref _released) != 0)
        {
            return;
        }

        using (await _gate.LockAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (Volatile.Read(ref _released) != 0)
            {
                return;
            }

            try
            {
                await release(handle, CancellationToken.None).ConfigureAwait(false);
                Volatile.Write(ref _released, 1);
            }
            catch (Exception exception)
            {
                Logger.LogConnectionScopedLockReleaseFailed(exception, Resource, LeaseId);
                throw;
            }
        }
    }

    /// <summary>
    /// Confirms the lock is still held. A connection-scoped lock lives as long as its connection and has no TTL, so
    /// nothing is extended and <see cref="RenewalCount"/> stays at zero; renewal answers only whether the lease is
    /// still this handle's.
    /// </summary>
    /// <param name="timeUntilExpires">Validated for cross-provider parity; otherwise ignored.</param>
    /// <param name="cancellationToken">Token observed before the ownership check.</param>
    /// <returns>
    /// <see langword="false"/> after this handle was released, after its connection was observed lost, or when the
    /// backing store no longer holds the lock; otherwise <see langword="true"/>.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeUntilExpires"/> is non-positive (other than <see cref="Timeout.InfiniteTimeSpan"/>) or exceeds the portable millisecond range.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public Task<bool> RenewAsync(TimeSpan? timeUntilExpires = null, CancellationToken cancellationToken = default)
    {
        _ = DistributedLockCoreHelpers.NormalizeTimeUntilExpires(timeUntilExpires, Timeout.InfiniteTimeSpan);
        cancellationToken.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _released) != 0 || handle.ConnectionLostToken.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        return isHeld(handle, cancellationToken).AsTask();
    }

    /// <summary>
    /// Disposes this handle. When <c>releaseOnDispose</c> was set at construction, calls <see cref="ReleaseAsync"/>
    /// and swallows any already-logged release failure so <c>await using</c> disposal never replaces an exception in
    /// flight from the guarded work. Call <see cref="ReleaseAsync"/> explicitly when the cleanup outcome must be
    /// observed. Idempotent — only the first call acts; subsequent calls return immediately.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (releaseOnDispose)
        {
            try
            {
                await ReleaseAsync().ConfigureAwait(false);
            }
#pragma warning disable ERP022 // ReleaseAsync already logged the failure; disposal never throws so await using does not mask caller exceptions.
            catch
            {
                // Intentionally empty.
            }
#pragma warning restore ERP022
        }
    }
}
