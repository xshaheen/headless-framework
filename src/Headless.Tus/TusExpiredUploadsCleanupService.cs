// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using FluentValidation;
using Headless.Tus.Internal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using tusdotnet.FileLocks;
using tusdotnet.Interfaces;
using tusdotnet.Stores;

namespace Headless.Tus;

/// <summary>
/// Periodically removes expired <em>incomplete</em> uploads, and the finished uploads whose retention deadline
/// passed on a store that holds one. Disk uploads are rechecked under the upload's file lock. Other stores own the
/// safety of <see cref="ITusUploadLifecycleStore.RemoveExpiredUploadsAsync"/> or
/// <see cref="ITusExpirationStore.RemoveExpiredFilesAsync"/>.
/// </summary>
/// <remarks>
/// tusdotnet only sets the <c>Upload-Expires</c> header; nothing removes expired uploads unless
/// the application runs a job like this one. <c>AddHeadlessTus</c> registers it against the host's
/// <see cref="ITusStore"/>. It does nothing when <see cref="TusExpiredUploadsCleanupOptions.Enabled"/> is
/// <see langword="false"/> or the store implements neither <see cref="ITusUploadLifecycleStore"/> nor
/// <see cref="ITusExpirationStore"/>. The application's observers are told before each removal on a store that
/// implements the first and on the disk store; any other store deletes in one call that names no upload. Otherwise the
/// first pass runs immediately at startup (reclaiming
/// uploads that expired while the app was down, matching tusdotnet's sample cleanup service),
/// then every <see cref="TusExpiredUploadsCleanupOptions.Interval"/>; failures are logged and
/// the loop continues. When a cleanup gate is registered (by <c>UseDistributedLocks</c>),
/// a node runs a pass only when it claims it, so one node sweeps per interval.
/// </remarks>
internal sealed partial class TusExpiredUploadsCleanupService(
    ITusStore store,
    IOptions<TusExpiredUploadsCleanupOptions> options,
    TimeProvider timeProvider,
    TusUploadLifecycle lifecycle,
    TusMetrics metrics,
    ILogger<TusExpiredUploadsCleanupService> logger,
    ITusExpiredUploadsCleanupGate? gate = null,
    ITusFileLockProvider? fileLockProvider = null
) : BackgroundService
{
    private readonly ITusFileLockProvider _fileLockProvider = fileLockProvider ?? InMemoryFileLockProvider.Instance;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            LogCleanupDisabled(logger);

            return;
        }

        if (store is not ITusExpirationStore and not ITusUploadLifecycleStore)
        {
            LogStoreHasNoExpiration(logger, store.GetType().Name);

            return;
        }

        if (lifecycle.HasObservers && store is not ITusUploadLifecycleStore and not TusDiskStore)
        {
            LogExpiryNotObserved(logger, store.GetType().Name);
        }

        // Immediate first pass: reclaim uploads that expired while the app was down.
        await _RunPassAsync(stoppingToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(options.Value.Interval, timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await _RunPassAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task _RunPassAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Hold the claim for most of the interval so the other nodes skip their ticks in it, but not all of it,
            // so this node's own next tick is not refused by its still-live claim.
            var interval = options.Value.Interval;

            if (
                gate is not null
                && !await gate.TryClaimPassAsync(interval - (interval / 10), stoppingToken).ConfigureAwait(false)
            )
            {
                LogCleanupPassSkipped(logger);
                return;
            }

            // The pass's own duration, in real time: it measures work, and the host clock may be one a test drives.
            var started = Stopwatch.GetTimestamp();
            var succeeded = false;

            try
            {
                var removed = store switch
                {
                    ITusUploadLifecycleStore lifecycleStore => await lifecycleStore
                        .RemoveExpiredUploadsAsync(_NotifyRemovingAsync, stoppingToken)
                        .ConfigureAwait(false),
                    TusDiskStore diskStore => await _RemoveExpiredDiskUploadsAsync(diskStore, stoppingToken)
                        .ConfigureAwait(false),
                    _ => await ((ITusExpirationStore)store)
                        .RemoveExpiredFilesAsync(stoppingToken)
                        .ConfigureAwait(false),
                };

                succeeded = true;
                metrics.UploadsRemoved(TusMetrics.ReasonExpired, removed);

                if (removed > 0)
                {
                    LogRemovedExpiredUploads(logger, removed);
                }
            }
            finally
            {
                metrics.CleanupPassCompleted(succeeded, Stopwatch.GetElapsedTime(started));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            LogCleanupFailed(logger, e);
        }
    }

    /// <summary>
    /// Tells the application's observers about an upload a store is about to remove. A failure is logged here,
    /// where the upload's endpoint is known, and passed on so the store keeps the upload.
    /// </summary>
    private async ValueTask _NotifyRemovingAsync(TusExpiredUpload upload, CancellationToken cancellationToken)
    {
        try
        {
            await lifecycle
                .NotifyRemovingAsync(
                    upload.FileId,
                    upload.Metadata,
                    upload.IsFinished ? TusUploadRemovalReason.RetentionExpired : TusUploadRemovalReason.Expired,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogObserverFailed(logger, e, upload.FileId);

            throw;
        }
    }

    private async Task<int> _RemoveExpiredDiskUploadsAsync(TusDiskStore diskStore, CancellationToken cancellationToken)
    {
        var candidates = await diskStore.GetExpiredFilesAsync(cancellationToken).ConfigureAwait(false);
        var removed = 0;

        foreach (var fileId in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fileLock = await _fileLockProvider.AquireLock(fileId).ConfigureAwait(false);

            if (!await fileLock.Lock().ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                if (!await diskStore.FileExistAsync(fileId, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                // TusDiskStore selects candidates against the system clock, which also drives tusdotnet expiry.
                var expiresAt = await diskStore.GetExpirationAsync(fileId, cancellationToken).ConfigureAwait(false);

                if (expiresAt is null || expiresAt >= TimeProvider.System.GetUtcNow())
                {
                    continue;
                }

                var length = await diskStore.GetUploadLengthAsync(fileId, cancellationToken).ConfigureAwait(false);

                if (
                    length is not null
                    && length == await diskStore.GetUploadOffsetAsync(fileId, cancellationToken).ConfigureAwait(false)
                )
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (lifecycle.HasObservers)
                {
                    var upload = new TusExpiredUpload
                    {
                        FileId = fileId,
                        Metadata = await diskStore
                            .GetUploadMetadataAsync(fileId, cancellationToken)
                            .ConfigureAwait(false),
                    };

                    await _NotifyRemovingAsync(upload, cancellationToken).ConfigureAwait(false);
                }

                await diskStore.DeleteFileAsync(fileId, cancellationToken).ConfigureAwait(false);
                removed++;
            }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // One upload's failure, an observer's included, must not keep the pass from the rest.
                LogUploadNotRemoved(logger, e, fileId);
            }
            finally
            {
                await fileLock.ReleaseIfHeld().ConfigureAwait(false);
            }
        }

        return removed;
    }

    [LoggerMessage(EventId = 3260, Level = LogLevel.Information, Message = "Removed {Count} expired upload(s)")]
    private static partial void LogRemovedExpiredUploads(ILogger logger, int count);

    [LoggerMessage(
        EventId = 3309,
        Level = LogLevel.Error,
        Message = "An upload observer failed before the removal of expired upload {FileId}; the upload is kept and tried again on the next pass"
    )]
    private static partial void LogObserverFailed(ILogger logger, Exception exception, string fileId);

    [LoggerMessage(
        EventId = 3310,
        Level = LogLevel.Error,
        Message = "Could not remove expired upload {FileId}; it is tried again on the next pass"
    )]
    private static partial void LogUploadNotRemoved(ILogger logger, Exception exception, string fileId);

    [LoggerMessage(
        EventId = 3311,
        Level = LogLevel.Warning,
        Message = "Upload observers are not told about expired uploads: store {StoreType} removes them in one call that names none. Implement ITusUploadLifecycleStore on the store to have them told"
    )]
    private static partial void LogExpiryNotObserved(ILogger logger, string storeType);

    [LoggerMessage(EventId = 3261, Level = LogLevel.Error, Message = "Expired-upload cleanup pass failed")]
    private static partial void LogCleanupFailed(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 3266,
        Level = LogLevel.Debug,
        Message = "Skipped the expired-upload cleanup pass: another node claimed it"
    )]
    private static partial void LogCleanupPassSkipped(ILogger logger);

    [LoggerMessage(EventId = 3259, Level = LogLevel.Debug, Message = "Expired-upload cleanup is disabled on this host")]
    private static partial void LogCleanupDisabled(ILogger logger);

    [LoggerMessage(
        EventId = 3269,
        Level = LogLevel.Information,
        Message = "Expired-upload cleanup has nothing to do: store {StoreType} does not support upload expiration"
    )]
    private static partial void LogStoreHasNoExpiration(ILogger logger, string storeType);
}

/// <summary>
/// Options for the job that removes expired incomplete uploads and finished uploads past their retention deadline.
/// </summary>
[PublicAPI]
public sealed class TusExpiredUploadsCleanupOptions
{
    /// <summary>Whether this host runs the cleanup job.</summary>
    /// <remarks>
    /// Defaults to <see langword="true"/>. Turn it off on hosts that should not sweep the store, for example
    /// when a dedicated worker runs the job for the whole deployment.
    /// </remarks>
    public bool Enabled { get; set; } = true;

    /// <summary>How often expired uploads are removed.</summary>
    /// <remarks>
    /// Defaults to 5 minutes. Each pass scans the store's uploads, so prefer a coarser interval
    /// for stores with many uploads. The expiration window itself is the upload endpoint's
    /// <see cref="TusUploadEndpointOptions.Expiration"/>, or <c>DefaultTusConfiguration.Expiration</c>
    /// on an endpoint mapped with tusdotnet's <c>MapTus</c>. In multi-node deployments every node runs its
    /// own loop against the same store. With <c>UseDistributedLocks</c> selected,
    /// the node that takes the cleanup lease runs the pass and holds the lease for 90% of the
    /// interval, so the store is swept about once per interval across the cluster. Without it,
    /// every node sweeps on every tick: deletions are idempotent so this is safe, but the scan
    /// load multiplies and the logged removal counts are per-node.
    /// </remarks>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);
}

internal sealed class TusExpiredUploadsCleanupOptionsValidator : AbstractValidator<TusExpiredUploadsCleanupOptions>
{
    public TusExpiredUploadsCleanupOptionsValidator()
    {
        RuleFor(x => x.Interval).GreaterThan(TimeSpan.Zero);
    }
}
