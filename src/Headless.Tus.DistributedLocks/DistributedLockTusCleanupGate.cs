// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;

namespace Headless.Tus;

/// <summary>
/// Cleanup gate backed by <see cref="IDistributedLock"/>: the node that takes the lease runs the pass, and the lease
/// expires on its own after the hold window, so a crashed node never blocks cleanup for longer than one interval.
/// </summary>
internal sealed class DistributedLockTusCleanupGate(IDistributedLock distributedLock, string resourcePrefix)
    : ITusExpiredUploadsCleanupGate
{
    private static readonly IAsyncDisposable _HeldByTtl = new NoopDisposable();

    // DistributedLockCoreHelpers caps finite lease TTLs below int.MaxValue ms (~24.8 days) for wire compatibility
    // (Redis PX / Lua), whereas PeriodicTimer accepts cleanup intervals up to uint.MaxValue - 1 ms (~49.7 days).
    private static readonly TimeSpan _MaxTtl = TimeSpan.FromMilliseconds(int.MaxValue - 1);

    // A colon cannot appear in the generated tus file ids that follow the same prefix with a dash, so this key never
    // contends with a file lock.
    private readonly string _resource = $"{resourcePrefix}:expired-uploads-cleanup";

    public async Task<IAsyncDisposable?> TryClaimPassAsync(TimeSpan holdFor, CancellationToken cancellationToken)
    {
        // Connection-scoped database locks (PostgreSQL, SQL Server) have no TTL (DefaultTimeUntilExpires == Infinite):
        // abandoning them with ReleaseOnDispose = false leaks the underlying connection and holds the lock forever.
        // Hold the lease for the duration of the pass and release it when the pass ends instead.
        var isConnectionScoped = distributedLock.DefaultTimeUntilExpires == Timeout.InfiniteTimeSpan;
        TimeSpan? ttl = isConnectionScoped ? null : (holdFor > _MaxTtl ? _MaxTtl : holdFor);

        var lease = await distributedLock
            .TryAcquireAsync(
                _resource,
                new DistributedLockAcquireOptions
                {
                    // Try once: a node that loses the race skips this tick rather than queueing a second sweep.
                    AcquireTimeout = TimeSpan.Zero,
                    // For TTL-backed locks, the lease outlives the pass on purpose so nodes whose ticks fall later in
                    // the same interval skip too; for connection-scoped locks, release when the pass finishes.
                    TimeUntilExpires = ttl,
                    ReleaseOnDispose = isConnectionScoped,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (lease is null)
        {
            return null;
        }

        if (isConnectionScoped)
        {
            return lease;
        }

        // Disposing stops tracking the handle without releasing the lease; the TTL ends it.
        await lease.DisposeAsync().ConfigureAwait(false);

        return _HeldByTtl;
    }

    private sealed class NoopDisposable : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
