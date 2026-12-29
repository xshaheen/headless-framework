// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Polly;

namespace Headless.DistributedLocks;

/// <summary>
/// Distributed reader-writer lock provider that allows concurrent readers and exclusive writers,
/// with writer preference (queued writers block new readers until promoted).
/// Implements <see cref="IDistributedReadWriteLock"/>; registered as a singleton by
/// <see cref="SetupDistributedLocks"/> and should not be instantiated directly.
/// </summary>
/// <remarks>
/// All acquire paths emit OpenTelemetry metrics and activities via
/// <see cref="DistributedLockMetrics"/> and <see cref="DistributedLocksDiagnostics"/>.
/// The release path uses a long-running Polly retry pipeline (15 attempts) shared with
/// <see cref="DistributedLock"/> to ensure that sustained storage unavailability does not
/// strand waiters indefinitely. Release is bounded by <see cref="DistributedLockOptions.DisposeTimeout"/>;
/// on timeout a warning is logged and the TTL-based expiry acts as the eventual consistency
/// mechanism.
/// </remarks>
internal sealed class DistributedReadWriteLock(
    IDistributedReadWriteLockStorage storage,
    IDistributedLockReleaseSignal releaseSignal,
    DistributedLockOptions lockOptions,
    IGuidGenerator guidGenerator,
    TimeProvider timeProvider,
    ILogger<DistributedReadWriteLock> logger
) : IDistributedReadWriteLock, IDistributedLockReleaseListener
{
    private static readonly TimeSpan _LongLockWarningThreshold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _NonBlockingAcquireDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _WaitingMarkerCleanupTimeout = TimeSpan.FromSeconds(5);
    private readonly ScopedDistributedReadWriteLockStorage _storage = new(storage, lockOptions.HostScopedKeyPrefix);
    private readonly LeaseMonitorRegistry _monitorRegistry = new(logger);
    private readonly ReleaseWaiterRegistry _releaseWaiters = new();
    private readonly int _maxResourceNameLength = lockOptions.MaxResourceNameLength;
    private readonly TimeSpan _writerWaitingMarkerTtl = lockOptions.WriterWaitingMarkerTtl;
    private readonly TimeSpan _disposeTimeout = lockOptions.DisposeTimeout;

    // Long-running release pipeline shared with the mutex provider. Release is a terminal state
    // write — if the caller's CT fires mid-retry we still want to clean up, so the release path
    // passes CancellationToken.None when executing the pipeline.
    private readonly ResiliencePipeline _releasePipeline = DistributedLockCoreHelpers.BuildReleasePipeline(logger);

    /// <inheritdoc/>
    public TimeProvider TimeProvider => timeProvider;

    /// <inheritdoc/>
    public ILogger Logger => logger;

    /// <inheritdoc/>
    public TimeSpan DefaultTimeUntilExpires { get; } = TimeSpan.FromMinutes(20);

    /// <inheritdoc/>
    public TimeSpan DefaultAcquireTimeout { get; } = TimeSpan.FromSeconds(30);

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <see cref="DistributedLockAcquireOptions.Monitoring"/> requires a finite
    /// lease but <see cref="DistributedLockAcquireOptions.TimeUntilExpires"/> is
    /// <see cref="Timeout.InfiniteTimeSpan"/>, or when the resource name exceeds
    /// <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="DistributedLockAcquireOptions.TimeUntilExpires"/> is negative or
    /// exceeds <see cref="int.MaxValue"/> milliseconds, or when
    /// <see cref="DistributedLockAcquireOptions.AcquireTimeout"/> is negative or exceeds
    /// <see cref="int.MaxValue"/> milliseconds.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">
    /// Thrown when the lock cannot be acquired before
    /// <see cref="DistributedLockAcquireOptions.AcquireTimeout"/> elapses (or
    /// <see cref="DefaultAcquireTimeout"/> when not specified).
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled.
    /// </exception>
    public async Task<IDistributedLease> AcquireReadLockAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        var acquired = await TryAcquireReadLockAsync(resource, options, cancellationToken).ConfigureAwait(false);

        return acquired
            ?? throw (
                options?.AcquireTimeout == TimeSpan.Zero
                    ? LockAcquisitionTimeoutException.ForTryOnceContention(resource)
                    : new LockAcquisitionTimeoutException(resource)
            );
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <see cref="DistributedLockAcquireOptions.Monitoring"/> requires a finite
    /// lease but <see cref="DistributedLockAcquireOptions.TimeUntilExpires"/> is
    /// <see cref="Timeout.InfiniteTimeSpan"/>, or when the resource name exceeds
    /// <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="DistributedLockAcquireOptions.TimeUntilExpires"/> is negative or
    /// exceeds <see cref="int.MaxValue"/> milliseconds, or when
    /// <see cref="DistributedLockAcquireOptions.AcquireTimeout"/> is negative or exceeds
    /// <see cref="int.MaxValue"/> milliseconds.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled.
    /// </exception>
    public Task<IDistributedLease?> TryAcquireReadLockAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        return _TryAcquireAsync(ReaderWriterLockMode.Read, resource, options, cancellationToken);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <see cref="DistributedLockAcquireOptions.Monitoring"/> requires a finite
    /// lease but <see cref="DistributedLockAcquireOptions.TimeUntilExpires"/> is
    /// <see cref="Timeout.InfiniteTimeSpan"/>, or when the resource name exceeds
    /// <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="DistributedLockAcquireOptions.TimeUntilExpires"/> is negative or
    /// exceeds <see cref="int.MaxValue"/> milliseconds, or when
    /// <see cref="DistributedLockAcquireOptions.AcquireTimeout"/> is negative or exceeds
    /// <see cref="int.MaxValue"/> milliseconds.
    /// </exception>
    /// <exception cref="LockAcquisitionTimeoutException">
    /// Thrown when the lock cannot be acquired before
    /// <see cref="DistributedLockAcquireOptions.AcquireTimeout"/> elapses (or
    /// <see cref="DefaultAcquireTimeout"/> when not specified).
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled.
    /// </exception>
    public async Task<IDistributedLease> AcquireWriteLockAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        var acquired = await TryAcquireWriteLockAsync(resource, options, cancellationToken).ConfigureAwait(false);

        return acquired
            ?? throw (
                options?.AcquireTimeout == TimeSpan.Zero
                    ? LockAcquisitionTimeoutException.ForTryOnceContention(resource)
                    : new LockAcquisitionTimeoutException(resource)
            );
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <see cref="DistributedLockAcquireOptions.Monitoring"/> requires a finite
    /// lease but <see cref="DistributedLockAcquireOptions.TimeUntilExpires"/> is
    /// <see cref="Timeout.InfiniteTimeSpan"/>, or when the resource name exceeds
    /// <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <see cref="DistributedLockAcquireOptions.TimeUntilExpires"/> is negative or
    /// exceeds <see cref="int.MaxValue"/> milliseconds, or when
    /// <see cref="DistributedLockAcquireOptions.AcquireTimeout"/> is negative or exceeds
    /// <see cref="int.MaxValue"/> milliseconds.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// Thrown when <paramref name="cancellationToken"/> is cancelled.
    /// </exception>
    public Task<IDistributedLease?> TryAcquireWriteLockAsync(
        string resource,
        DistributedLockAcquireOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        return _TryAcquireAsync(ReaderWriterLockMode.Write, resource, options, cancellationToken);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the resource name exceeds <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    public async Task<bool> IsReadLockedAsync(string resource, CancellationToken cancellationToken = default)
    {
        _ValidateResource(resource);

        return await _storage.IsReadLockedAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the resource name exceeds <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    public async Task<bool> IsWriteLockedAsync(string resource, CancellationToken cancellationToken = default)
    {
        _ValidateResource(resource);

        return await _storage.IsWriteLockedAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the resource name exceeds <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    public async Task<long> GetReaderCountAsync(string resource, CancellationToken cancellationToken = default)
    {
        _ValidateResource(resource);

        return await _storage.GetReaderCountAsync(resource, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Renews the lease for <paramref name="resource"/> in the given <paramref name="mode"/>.
    /// Delegates to the appropriate storage extend method based on mode.
    /// Returns <see langword="true"/> when the lease was extended;
    /// <see langword="false"/> when the lease has been lost (expired, evicted, or writer-preference
    /// refusal for read leases).
    /// Called by <see cref="DisposableReaderWriterLock"/> during auto-extend or manual
    /// <see cref="DistributedLockHandleBase.RenewAsync"/> calls.
    /// </summary>
    /// <param name="mode">Whether this is a read or write lease renewal.</param>
    /// <param name="resource">The locked resource name.</param>
    /// <param name="leaseId">The lease identifier to renew.</param>
    /// <param name="timeUntilExpires">
    /// New TTL. <see langword="null"/> falls back to <see cref="DefaultTimeUntilExpires"/>;
    /// <see cref="Timeout.InfiniteTimeSpan"/> is mapped to <see langword="null"/> (no expiry,
    /// write-mode only; read leases always receive a finite TTL).
    /// </param>
    /// <param name="cancellationToken">Token to cancel the storage round-trip.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace,
    /// or when <paramref name="leaseId"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the resource name exceeds <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="mode"/> is an unrecognized <see cref="ReaderWriterLockMode"/> value.
    /// </exception>
    internal Task<bool> RenewAsync(
        ReaderWriterLockMode mode,
        string resource,
        string leaseId,
        TimeSpan? timeUntilExpires = null,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateResource(resource);
        Argument.IsNotNullOrWhiteSpace(leaseId);

        timeUntilExpires = DistributedLockCoreHelpers.NormalizeTimeUntilExpires(
            timeUntilExpires,
            DefaultTimeUntilExpires
        );

        return mode switch
        {
            // Read renew also clamps null/infinite to the default — see _TryAcquireStorageAsync
            // for rationale.
            ReaderWriterLockMode.Read => _storage
                .TryExtendReadAsync(resource, leaseId, timeUntilExpires ?? DefaultTimeUntilExpires, cancellationToken)
                .AsTask(),
            ReaderWriterLockMode.Write => _storage
                .TryExtendWriteAsync(resource, leaseId, timeUntilExpires, cancellationToken)
                .AsTask(),
            _ => throw new InvalidOperationException("Unknown reader-writer lock mode."),
        };
    }

    /// <summary>
    /// Checks whether the caller's <paramref name="leaseId"/> is still present in storage for
    /// <paramref name="resource"/> in the given <paramref name="mode"/>. Used by the monitoring
    /// loop as an ownership probe when <see cref="DisposableReaderWriterLock.ClassifyRenewFailure"/>
    /// returns <see langword="null"/>. Result is advisory only.
    /// Returns <see langword="true"/> when the lease is still held;
    /// <see langword="false"/> when it has been lost.
    /// </summary>
    /// <param name="mode">Whether to validate a read or write lease.</param>
    /// <param name="resource">The locked resource name.</param>
    /// <param name="leaseId">The lease identifier to validate.</param>
    /// <param name="cancellationToken">Token to cancel the storage round-trip.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace,
    /// or when <paramref name="leaseId"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the resource name exceeds <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="mode"/> is an unrecognized <see cref="ReaderWriterLockMode"/> value.
    /// </exception>
    internal Task<bool> ValidateAsync(
        ReaderWriterLockMode mode,
        string resource,
        string leaseId,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateResource(resource);
        Argument.IsNotNullOrWhiteSpace(leaseId);

        return mode switch
        {
            ReaderWriterLockMode.Read => _storage.ValidateReadAsync(resource, leaseId, cancellationToken).AsTask(),
            ReaderWriterLockMode.Write => _storage.ValidateWriteAsync(resource, leaseId, cancellationToken).AsTask(),
            _ => throw new InvalidOperationException("Unknown reader-writer lock mode."),
        };
    }

    /// <summary>
    /// Releases the lease identified by <paramref name="leaseId"/> for <paramref name="resource"/>
    /// in the given <paramref name="mode"/>. The release path retries up to 15 times via a shared
    /// Polly pipeline and is bounded by <see cref="DistributedLockOptions.DisposeTimeout"/>; on
    /// timeout a warning is logged and the TTL acts as eventual cleanup. After storage release,
    /// any active lease monitor is disposed, and the release is announced through the registered
    /// <see cref="IDistributedLockReleaseSignal"/> to wake waiters, without waiting for any transport.
    /// Takes no cancellation token: the storage release always runs to completion so disposal is not
    /// interrupted by caller cancellation, and the announcement outlives the call.
    /// </summary>
    /// <param name="mode">Whether to release a read or write lease.</param>
    /// <param name="resource">The locked resource name.</param>
    /// <param name="leaseId">The lease identifier to release.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="resource"/> is <see langword="null"/> or whitespace,
    /// or when <paramref name="leaseId"/> is <see langword="null"/> or whitespace.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when the resource name exceeds <see cref="DistributedLockOptions.MaxResourceNameLength"/>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// Thrown when <paramref name="mode"/> is an unrecognized <see cref="ReaderWriterLockMode"/> value.
    /// </exception>
    internal async Task ReleaseAsync(
        ReaderWriterLockMode mode,
        string resource,
        string leaseId,
        bool notifyWaiters = true
    )
    {
        _ValidateResource(resource);
        Argument.IsNotNullOrWhiteSpace(leaseId);

        // Release is a terminal-state write. Per <see cref="DisposableReaderWriterLock.DisposeAsync"/>
        // contract, sustained storage unreachability can keep this pipeline retrying for the full
        // retry budget. Use CancellationToken.None so the retry pipeline completes even if the
        // caller's CT fires — the storage-level cleanup is the source of truth for whether waiters
        // can proceed. Same convention as the mutex provider.
        //
        // Static state-tuple eliminates the per-call closure allocation that the mutex provider's
        // RenewAsync avoids via the same pattern.
        //
        // The outer WaitAsync(disposeTimeout) caps how long ReleaseAsync waits for the pipeline.
        // On timeout we log a warning and return — the pipeline continues running in the background
        // and the storage's per-record TTL is the eventual consistency mechanism. This guarantees
        // application shutdown is never blocked beyond DisposeTimeout (default 10s) even under
        // sustained storage unavailability.
        var releaseTask = mode switch
        {
            ReaderWriterLockMode.Read => _releasePipeline
                .ExecuteAsync(
                    static async (state, ct) =>
                    {
                        var (storage, resource, leaseId) = state;
                        await storage.ReleaseReadAsync(resource, leaseId, ct).ConfigureAwait(false);
                    },
                    (_storage, resource, leaseId),
                    CancellationToken.None
                )
                .AsTask(),
            ReaderWriterLockMode.Write => _releasePipeline
                .ExecuteAsync(
                    static async (state, ct) =>
                    {
                        var (storage, resource, leaseId) = state;
                        await storage.ReleaseWriteAsync(resource, leaseId, ct).ConfigureAwait(false);
                    },
                    (_storage, resource, leaseId),
                    CancellationToken.None
                )
                .AsTask(),
            _ => throw new InvalidOperationException("Unknown reader-writer lock mode."),
        };

        try
        {
            await releaseTask.WaitAsync(_disposeTimeout, timeProvider, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            DistributedLockCoreHelpers.ObserveAbandonedReleaseTask(releaseTask, logger, resource, leaseId);
            logger.LogLockReleaseTimedOut(resource, leaseId, _disposeTimeout);
        }

        var monitor = _monitorRegistry.TryDeregister(resource, leaseId);

        if (monitor is not null)
        {
            try
            {
                await monitor.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogLeaseMonitorFaulted(exception, resource, leaseId);
            }
        }

        if (notifyWaiters)
        {
            DistributedLockCoreHelpers.AnnounceRelease(releaseSignal, logger, resource, leaseId);
        }
    }

    private async Task<IDistributedLease?> _TryAcquireAsync(
        ReaderWriterLockMode mode,
        string resource,
        DistributedLockAcquireOptions? acquireOptions,
        CancellationToken cancellationToken
    )
    {
        _ValidateResource(resource);
        acquireOptions ??= new DistributedLockAcquireOptions();
        DistributedLockCoreHelpers.ValidateAcquireTimeout(acquireOptions.AcquireTimeout);
        DistributedLockCoreHelpers.ValidateReleaseNotification(acquireOptions);
        cancellationToken.ThrowIfCancellationRequested();

        var timeUntilExpires = DistributedLockCoreHelpers.NormalizeTimeUntilExpires(
            acquireOptions.TimeUntilExpires,
            DefaultTimeUntilExpires
        );
        var monitorLease = acquireOptions.Monitoring != LockMonitoringMode.None;
        var autoExtend = acquireOptions.Monitoring == LockMonitoringMode.AutoExtend;
        var leaseDuration = DistributedLockCoreHelpers.RequireFiniteLeaseDuration(timeUntilExpires, monitorLease);
        var acquireTimeout = acquireOptions.AcquireTimeout;
        var leaseId = guidGenerator.Create().ToString("N");
        Ensure.False(leaseId.Contains(':', StringComparison.Ordinal), "Reader-writer lock ids cannot contain ':'.");

        using var activity = _StartLockActivity(mode, resource);
        var timestamp = timeProvider.GetTimestamp();

        if (acquireTimeout == TimeSpan.Zero)
        {
            return await _TryAcquireOnceAsync(
                    mode,
                    resource,
                    leaseId,
                    timeUntilExpires,
                    timestamp,
                    acquireOptions.ReleaseOnDispose,
                    monitorLease,
                    autoExtend,
                    leaseDuration,
                    acquireOptions.NotifyWaitersOnRelease,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        using var timeoutCts = timeProvider.CreateCancellationTokenSource(acquireTimeout ?? DefaultAcquireTimeout);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);

        var gotLock = false;
        var retryAttempt = 0;
        var isFirstAttempt = true;
        // Set when the store may hold state for this lease that a failed acquire must remove: the writer-waiting
        // marker a contended write plants, or a grant (reader entry or writer key) the store committed before the
        // client saw a cancellation or fault. A routine contended read leaves nothing, so it skips the round trip.
        var releaseOnFailure = false;
        ReleaseWaiterRegistry.Entry? releaseWaiter = null;

        // Taken before each attempt; after the loop it is the send time of the attempt that won, which is the
        // earliest moment the store can have started the lease's TTL.
        long acquireTimestamp = 0;

        try
        {
            do
            {
                var attemptToken = isFirstAttempt && timeoutCts.IsCancellationRequested ? cancellationToken : cts.Token;
                isFirstAttempt = false;

                try
                {
                    acquireTimestamp = timeProvider.GetTimestamp();
                    gotLock = await _TryAcquireStorageAsync(mode, resource, leaseId, timeUntilExpires, attemptToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The store may have committed this attempt (a reader entry, the writer key, or the
                    // writer-waiting marker) before the client observed cancellation, so the finally block
                    // issues the idempotent release.
                    releaseOnFailure = true;

                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }

                    break;
                }
                catch (Exception e) when (e is not (ObjectDisposedException or InvalidOperationException))
                {
                    logger.LogErrorAcquiringLockElapsed(e, resource, leaseId, timeProvider, timestamp);

                    // A transient failure can surface after the store committed this attempt. Release it before
                    // retrying, as the mutex does: a stranded reader entry blocks every writer until its TTL, and a
                    // stranded writer key makes every retry of this lease report contention. The exit release
                    // still runs, because this one can fail in the same outage.
                    await _ReleaseOrphanLeaseAsync(mode, resource, leaseId).ConfigureAwait(false);
                    releaseOnFailure = true;
                }

                if (gotLock)
                {
                    break;
                }

                if (mode == ReaderWriterLockMode.Write)
                {
                    releaseOnFailure = true;
                }

                if (cts.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    break;
                }

                releaseWaiter ??= _releaseWaiters.Enter(resource);

                // Wake on a release signal for this resource, the end of the backoff, the acquire timeout, or caller
                // cancellation, so a released lock is retried at once instead of after the full backoff.
                var delayAmount = DistributedLockCoreHelpers.GetBackoffDelay(retryAttempt++);
                using var delayCts = timeProvider.CreateCancellationTokenSource(delayAmount);
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(delayCts.Token, cts.Token);
                await releaseWaiter.WaitAsync(waitCts.Token).ConfigureAwait(false);

                // The wait ends silently on cancellation, so a caller cancel must surface here as it did before.
                cancellationToken.ThrowIfCancellationRequested();
            } while (!cts.IsCancellationRequested);
        }
        finally
        {
            _releaseWaiters.Exit(resource, releaseWaiter);

            if (!gotLock && releaseOnFailure)
            {
                await _ReleaseOrphanLeaseAsync(mode, resource, leaseId).ConfigureAwait(false);
            }
        }

        var timeWaitedForLock = timeProvider.GetElapsedTime(timestamp);
        DistributedLockMetrics.LockWaitTime.Record(timeWaitedForLock.TotalMilliseconds);

        if (!gotLock)
        {
            DistributedLockMetrics.LockFailed.Add(1, DistributedLockMetrics.ReasonContended);
            return null;
        }

        if (timeWaitedForLock > _LongLockWarningThreshold)
        {
            logger.LogLongLockAcquired(resource, leaseId, timeWaitedForLock);
        }
        else
        {
            logger.LogAcquiredLock(resource, leaseId, timeWaitedForLock);
        }

        return _CreateLockHandle(
            mode,
            resource,
            leaseId,
            leaseDuration,
            timeWaitedForLock,
            acquireTimestamp,
            acquireOptions.ReleaseOnDispose,
            monitorLease,
            autoExtend,
            acquireOptions.NotifyWaitersOnRelease
        );
    }

    private async Task<IDistributedLease?> _TryAcquireOnceAsync(
        ReaderWriterLockMode mode,
        string resource,
        string leaseId,
        TimeSpan? timeUntilExpires,
        long timestamp,
        bool releaseOnDispose,
        bool monitorLease,
        bool autoExtend,
        TimeSpan leaseDuration,
        bool notifyWaitersOnRelease,
        CancellationToken callerToken
    )
    {
        using var safetyCts = timeProvider.CreateCancellationTokenSource(_NonBlockingAcquireDeadline);
        using var linkedCts = callerToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(safetyCts.Token, callerToken)
            : null;

        var attemptToken = linkedCts?.Token ?? safetyCts.Token;
        bool gotLock;
        var safetyDeadlineFired = false;
        var orphanReleased = false;
        var acquireTimestamp = timeProvider.GetTimestamp();

        try
        {
            gotLock = await _TryAcquireStorageAsync(mode, resource, leaseId, timeUntilExpires, attemptToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The store may have committed the attempt (a reader entry, the writer key, or the
            // writer-waiting marker) before the client observed cancellation. Run the idempotent
            // release BEFORE rethrowing so a caller-cancelled try-once doesn't strand it until TTL expiry.
            await _ReleaseOrphanLeaseAsync(mode, resource, leaseId).ConfigureAwait(false);
            orphanReleased = true;

            if (callerToken.IsCancellationRequested)
            {
                throw;
            }

            // Caller has not cancelled, so an OCE here is the safety deadline firing (the
            // lock-store stalled past `_NonBlockingAcquireDeadline`). Confirm via the safety CTS
            // rather than the caller token alone, so an unrelated storage-thrown OCE falls
            // through to `reason=contended` instead of being mislabeled a stall (#320).
            safetyDeadlineFired = safetyCts.IsCancellationRequested;
            gotLock = false;
        }
        catch (Exception e) when (e is not (ObjectDisposedException or InvalidOperationException))
        {
            logger.LogErrorAcquiringLockElapsed(e, resource, leaseId, timeProvider, timestamp);
            gotLock = false;

            // A transient failure can surface after the store committed a reader entry, which would then block
            // every writer until its TTL. Write mode is released by the contended branch below.
            if (mode == ReaderWriterLockMode.Read)
            {
                await _ReleaseOrphanLeaseAsync(mode, resource, leaseId).ConfigureAwait(false);
            }
        }

        var timeWaitedForLock = timeProvider.GetElapsedTime(timestamp);
        DistributedLockMetrics.LockWaitTime.Record(timeWaitedForLock.TotalMilliseconds);

        if (!gotLock)
        {
            // Only writers can plant the waiting marker (the Lua write-acquire script does it
            // after a contended return). Routine read contention leaves nothing behind, so it
            // skips the round trip; a read that was cancelled or faulted was released in its
            // catch above, and an already-cleaned-up cancellation does not repeat the round trip.
            if (mode == ReaderWriterLockMode.Write && !orphanReleased)
            {
                await _ReleaseOrphanLeaseAsync(mode, resource, leaseId).ConfigureAwait(false);
            }

            if (safetyDeadlineFired)
            {
                DistributedLockMetrics.LockFailed.Add(1, DistributedLockMetrics.ReasonStalled);
                logger.LogTryOnceSafetyDeadlineFired(resource, leaseId, timeWaitedForLock);
            }
            else
            {
                DistributedLockMetrics.LockFailed.Add(1, DistributedLockMetrics.ReasonContended);
            }

            return null;
        }

        return _CreateLockHandle(
            mode,
            resource,
            leaseId,
            leaseDuration,
            timeWaitedForLock,
            acquireTimestamp,
            releaseOnDispose,
            monitorLease,
            autoExtend,
            notifyWaitersOnRelease
        );
    }

    private ValueTask<bool> _TryAcquireStorageAsync(
        ReaderWriterLockMode mode,
        string resource,
        string leaseId,
        TimeSpan? timeUntilExpires,
        CancellationToken cancellationToken
    )
    {
        return mode switch
        {
            // Reader entries MUST carry a finite TTL. The Lua TryAcquireReadLock used to plant a
            // "0" sentinel for null/infinite TTL, but that left zombie entries in the reader HASH
            // forever — a never-released reader (process crash, cancelled task) would block all
            // future writers indefinitely. Clamping to DefaultTimeUntilExpires guarantees every
            // reader entry has a bound on how long it can strand the resource. Writers can still
            // accept infinite TTL because the writer is a single-key SET that the provider's
            // release path always reaches.
            ReaderWriterLockMode.Read => _storage.TryAcquireReadAsync(
                resource,
                leaseId,
                timeUntilExpires ?? DefaultTimeUntilExpires,
                cancellationToken
            ),
            ReaderWriterLockMode.Write => _storage.TryAcquireWriteAsync(
                resource,
                leaseId,
                DistributedLockCoreHelpers.GetWriterWaitingId(leaseId),
                timeUntilExpires,
                _writerWaitingMarkerTtl,
                cancellationToken
            ),
            _ => throw new InvalidOperationException("Unknown reader-writer lock mode."),
        };
    }

    private DisposableReaderWriterLock _CreateLockHandle(
        ReaderWriterLockMode mode,
        string resource,
        string leaseId,
        TimeSpan leaseDuration,
        TimeSpan timeWaitedForLock,
        long acquireTimestamp,
        bool releaseOnDispose,
        bool monitorLease,
        bool autoExtend,
        bool notifyWaitersOnRelease
    )
    {
        var handle = new DisposableReaderWriterLock(
            mode,
            resource,
            leaseId,
            leaseDuration,
            timeWaitedForLock,
            acquireTimestamp,
            this,
            releaseOnDispose,
            autoExtend,
            lockOptions,
            timeProvider,
            _DeregisterMonitor,
            logger,
            notifyWaitersOnRelease
        );

        if (!monitorLease)
        {
            return handle;
        }

#pragma warning disable CA2000 // Ownership is transferred to the returned handle and drained from DisposeAsync.
        var monitor = new LeaseMonitor(handle, timeProvider, logger);
#pragma warning restore CA2000
        _monitorRegistry.Register(resource, leaseId, monitor);
        handle.AttachMonitor(monitor);

        return handle;
    }

    /// <summary>
    /// Best-effort release of whatever a failed acquire may have left in the store for <paramref name="leaseId"/>:
    /// the reader entry for Read, and the writer key or writer-waiting marker for Write. Both store calls
    /// compare on the lease id, so they are idempotent and never touch another holder's lease.
    /// </summary>
    private async Task _ReleaseOrphanLeaseAsync(ReaderWriterLockMode mode, string resource, string leaseId)
    {
        try
        {
            using var cleanupCts = timeProvider.CreateCancellationTokenSource(_WaitingMarkerCleanupTimeout);

            if (mode == ReaderWriterLockMode.Read)
            {
                await _storage.ReleaseReadAsync(resource, leaseId, cleanupCts.Token).ConfigureAwait(false);
            }
            else
            {
                await _storage.ReleaseWriteAsync(resource, leaseId, cleanupCts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            logger.LogBestEffortLockCleanupFailed(exception, resource, leaseId);
        }
    }

    private void _DeregisterMonitor(string resource, string leaseId)
    {
        _ = _monitorRegistry.TryDeregister(resource, leaseId);
    }

    void IDistributedLockReleaseListener.OnReleased(string resource, string leaseId)
    {
        logger.LogGotLockReleasedMessage(resource, leaseId);

        // Wakes a blocked acquirer only. Lease monitors are not nudged: every reader release would make each
        // held lease re-validate against storage, adding round trips the reader-writer lock never made before.
        _releaseWaiters.Signal(resource);
    }

    /// <summary>
    /// Returns the number of active lease monitors registered for <paramref name="resource"/>.
    /// Intended for testing and diagnostics only; not part of the public API contract.
    /// </summary>
    internal int GetActiveMonitorCount(string resource)
    {
        return _monitorRegistry.GetMonitorCount(resource);
    }

    private void _ValidateResource(string resource)
    {
        Argument.IsNotNullOrWhiteSpace(resource);
        Argument.IsPortableKey(resource);
        Argument.IsLessThanOrEqualTo(resource.Length, _maxResourceNameLength, paramName: nameof(resource));
    }

    private static Activity? _StartLockActivity(ReaderWriterLockMode mode, string resource)
    {
        var activity = DistributedLocksDiagnostics.Start("reader-writer-lock.acquire");

        if (activity is null)
        {
            return null;
        }

        activity.AddTag("headless.lock.resource", resource);
        activity.AddTag("headless.lock.mode", _GetModeTag(mode));
        activity.DisplayName = $"Reader-writer lock: {resource}";

        return activity;
    }

    private static string _GetModeTag(ReaderWriterLockMode mode)
    {
        return mode switch
        {
            ReaderWriterLockMode.Read => "read",
            ReaderWriterLockMode.Write => "write",
            _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown reader-writer lock mode."),
        };
    }
}
