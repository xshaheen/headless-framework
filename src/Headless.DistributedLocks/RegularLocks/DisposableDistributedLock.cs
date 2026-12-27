// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Logging;

namespace Headless.DistributedLocks;

/// <summary>
/// The concrete <see cref="DistributedLockHandleBase"/> for mutex (exclusive) locks acquired through
/// <see cref="DistributedLock"/>. Delegates all storage operations back to the originating
/// <see cref="IDistributedLock"/> provider, which applies the retry pipeline and key scoping.
/// </summary>
internal sealed class DisposableDistributedLock : DistributedLockHandleBase
{
    private readonly IDistributedLock _lockProvider;
    private readonly bool _notifyWaitersOnRelease;

    /// <summary>
    /// Creates a new mutex lock handle. Ownership must have already been acquired in storage before
    /// constructing this handle; the constructor does not perform any storage operations.
    /// </summary>
    /// <param name="resource">The resource name for which the lock was acquired.</param>
    /// <param name="leaseId">The unique lease identifier assigned to this holder.</param>
    /// <param name="fencingToken">The fencing token issued by the backend, or <see langword="null"/> if unsupported.</param>
    /// <param name="leaseDuration">The finite TTL of the lease (used for monitoring cadence calculation).</param>
    /// <param name="timeWaitedForLock">The wall-clock time spent waiting before the lock was granted.</param>
    /// <param name="acquireTimestamp">Timestamp taken immediately before the storage call that granted the lock.</param>
    /// <param name="lockProvider">The provider used for renew, validate, and release operations.</param>
    /// <param name="releaseOnDispose">When <see langword="true"/>, <see cref="DistributedLockHandleBase.DisposeAsync"/> calls <see cref="DistributedLockHandleBase.ReleaseAsync"/>.</param>
    /// <param name="autoExtend">When <see langword="true"/>, the attached monitor extends the TTL at each cadence tick instead of only validating.</param>
    /// <param name="options">Lock configuration used to compute monitoring cadence and dispose timeout.</param>
    /// <param name="timeProvider">Time provider for elapsed-time and timestamp measurements.</param>
    /// <param name="deregisterMonitor">Callback invoked after the monitor is disposed to remove it from the provider's registry.</param>
    /// <param name="logger">Logger for dispose, renew, and monitor lifecycle events.</param>
    /// <param name="notifyWaitersOnRelease">When <see langword="false"/>, release skips the wake-up signal.</param>
    internal DisposableDistributedLock(
        string resource,
        string leaseId,
        LockFencingToken? fencingToken,
        TimeSpan leaseDuration,
        TimeSpan timeWaitedForLock,
        long acquireTimestamp,
        IDistributedLock lockProvider,
        bool releaseOnDispose,
        bool autoExtend,
        DistributedLockOptions options,
        TimeProvider timeProvider,
        Action<string, string>? deregisterMonitor,
        ILogger logger,
        bool notifyWaitersOnRelease = true
    )
        : base(
            resource,
            leaseId,
            fencingToken,
            leaseDuration,
            timeWaitedForLock,
            acquireTimestamp,
            releaseOnDispose,
            autoExtend,
            options,
            timeProvider,
            deregisterMonitor,
            logger
        )
    {
        _lockProvider = lockProvider;
        _notifyWaitersOnRelease = notifyWaitersOnRelease;
    }

    /// <summary>
    /// Extends the lease TTL in storage via the owning <see cref="IDistributedLock"/> provider.
    /// <see langword="null"/> applies the provider's <see cref="IDistributedLockEnvironment.DefaultTimeUntilExpires"/>.
    /// </summary>
    protected override async Task<bool> RenewCoreAsync(TimeSpan? timeUntilExpires, CancellationToken cancellationToken)
    {
        if (Logger.IsEnabled(LogLevel.Trace))
        {
            Logger.LogDisposableLockRenewing(Resource, LeaseId);
        }

        var result = await _lockProvider
            .RenewAsync(Resource, LeaseId, timeUntilExpires, cancellationToken)
            .ConfigureAwait(false);

        if (!result)
        {
            Logger.LogDisposableLockRenewFailed(Resource, LeaseId);

            return false;
        }

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDisposableLockRenewed(Resource, LeaseId);
        }

        return true;
    }

    // The mutex provider applies its default for null. It sends an infinite TTL to the store as null, which keeps the
    // key's current expiry, so the lease still expires when it did and the loss deadline stays where it was.
    protected override TimeSpan? GetAppliedRenewTtl(TimeSpan? timeUntilExpires)
    {
        return timeUntilExpires == Timeout.InfiniteTimeSpan
            ? null
            : timeUntilExpires ?? _lockProvider.DefaultTimeUntilExpires;
    }

    protected override Task<bool> RenewLeaseAsync(CancellationToken cancellationToken)
    {
        return _lockProvider.RenewAsync(Resource, LeaseId, LeaseDuration, cancellationToken);
    }

    protected override async Task<bool> ValidateOwnershipAsync(CancellationToken cancellationToken)
    {
        var currentLockId = await _lockProvider.GetLeaseIdAsync(Resource, cancellationToken).ConfigureAwait(false);

        return string.Equals(currentLockId, LeaseId, StringComparison.Ordinal);
    }

    protected override Task ReleaseCoreAsync()
    {
        // Only DistributedLock creates a handle with the wake-up off, and it passes itself as the provider.
        return !_notifyWaitersOnRelease && _lockProvider is DistributedLock provider
            ? provider.ReleaseCoreAsync(Resource, LeaseId, notifyWaiters: false)
            : _lockProvider.ReleaseAsync(Resource, LeaseId, CancellationToken.None);
    }

    protected override void OnMonitorDisposeFailed(Exception exception)
    {
        Logger.LogDisposableLockMonitorDisposeFailed(exception, Resource, LeaseId);
    }
}

internal static partial class DisposableDistributedLockLog
{
    /// <summary>Logs the start of a manual renewal attempt (Trace).</summary>
    [LoggerMessage(
        EventId = 40,
        EventName = "DisposableLockRenewing",
        Level = LogLevel.Trace,
        Message = "Renewing lock {Resource} ({LeaseId})"
    )]
    internal static partial void LogDisposableLockRenewing(this ILogger logger, string resource, string leaseId);

    /// <summary>Logs that a renewal attempt found the lease absent from storage (Debug).</summary>
    [LoggerMessage(
        EventId = 41,
        EventName = "DisposableLockRenewFailed",
        Level = LogLevel.Debug,
        Message = "Unable to renew lock {Resource} ({LeaseId})"
    )]
    internal static partial void LogDisposableLockRenewFailed(this ILogger logger, string resource, string leaseId);

    /// <summary>Logs a successful manual renewal (Debug).</summary>
    [LoggerMessage(
        EventId = 42,
        EventName = "DisposableLockRenewed",
        Level = LogLevel.Debug,
        Message = "Renewed lock {Resource} ({LeaseId})"
    )]
    internal static partial void LogDisposableLockRenewed(this ILogger logger, string resource, string leaseId);

    /// <summary>Logs the start of the storage release call during dispose (Debug).</summary>
    [LoggerMessage(
        EventId = 43,
        EventName = "DisposableLockReleasing",
        Level = LogLevel.Debug,
        Message = "Releasing lock: R={Resource} Id={LeaseId} after {Duration:g}"
    )]
    internal static partial void LogDisposableLockReleasing(
        this ILogger logger,
        string resource,
        string leaseId,
        TimeSpan duration
    );

    /// <summary>Logs the start of DisposeAsync (Trace).</summary>
    [LoggerMessage(
        EventId = 44,
        EventName = "DisposableLockDisposing",
        Level = LogLevel.Trace,
        Message = "Disposing lock: R={Resource} Id={LeaseId}"
    )]
    internal static partial void LogDisposableLockDisposing(this ILogger logger, string resource, string leaseId);

    /// <summary>Logs a failure during the dispose-time release call (Error).</summary>
    [LoggerMessage(
        EventId = 45,
        EventName = "DisposableLockReleaseFailed",
        Level = LogLevel.Error,
        Message = "Unable to release lock: R={Resource} Id={LeaseId}"
    )]
    internal static partial void LogDisposableLockReleaseFailed(
        this ILogger logger,
        Exception exception,
        string resource,
        string leaseId
    );

    /// <summary>Logs completion of DisposeAsync (Trace).</summary>
    [LoggerMessage(
        EventId = 46,
        EventName = "DisposableLockDisposed",
        Level = LogLevel.Trace,
        Message = "Disposed lock: R={Resource} Id={LeaseId}"
    )]
    internal static partial void LogDisposableLockDisposed(this ILogger logger, string resource, string leaseId);

    /// <summary>Logs a failure to dispose the attached lease monitor before releasing the lock (Warning).</summary>
    [LoggerMessage(
        EventId = 47,
        EventName = "DisposableLockMonitorDisposeFailed",
        Level = LogLevel.Warning,
        Message = "Unable to dispose lease monitor before releasing lock: R={Resource} Id={LeaseId}"
    )]
    internal static partial void LogDisposableLockMonitorDisposeFailed(
        this ILogger logger,
        Exception exception,
        string resource,
        string leaseId
    );
}
