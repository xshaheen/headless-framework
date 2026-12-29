// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Tus.Internal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using tusdotnet.Interfaces;

namespace Headless.Tus;

/// <summary>
/// Periodically removes expired <em>incomplete</em> uploads, and the finished uploads whose retention deadline
/// passed on a store that holds one. The store owns the safety of
/// <see cref="ITusUploadLifecycleStore.RemoveExpiredUploadsAsync"/> or
/// <see cref="ITusExpirationStore.RemoveExpiredFilesAsync"/>.
/// </summary>
/// <remarks>
/// tusdotnet only sets the <c>Upload-Expires</c> header; nothing removes expired uploads unless
/// the application runs a job like this one. <c>AddHeadlessTus</c> registers it against the host's
/// <see cref="ITusStore"/>. It does nothing when <see cref="TusExpiredUploadsCleanupOptions.Enabled"/> is
/// <see langword="false"/> or the store implements neither <see cref="ITusUploadLifecycleStore"/> nor
/// <see cref="ITusExpirationStore"/>. The application's observers are told before each removal on a store that
/// implements the first; any other store deletes in one call that names no upload. Otherwise the first pass runs
/// immediately at startup (reclaiming
/// uploads that expired while the app was down, matching tusdotnet's sample cleanup service),
/// then each next pass runs <see cref="TusExpiredUploadsCleanupOptions.Interval"/> after the previous one ends,
/// measured on the registered <see cref="TimeProvider"/>; failures are logged and the loop continues.
/// When a cleanup gate is registered (by <c>UseDistributedLocks</c>), a node runs a pass only when it claims it, so one node sweeps per interval.
/// </remarks>
internal sealed partial class TusExpiredUploadsCleanupService(
    ITusStore store,
    IOptions<TusExpiredUploadsCleanupOptions> options,
    TimeProvider timeProvider,
    TusUploadLifecycle lifecycle,
    TusMetrics metrics,
    ILogger<TusExpiredUploadsCleanupService> logger,
    ITusExpiredUploadsCleanupGate? gate = null
) : BackgroundService
{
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

        if (lifecycle.HasObservers && store is not ITusUploadLifecycleStore)
        {
            LogExpiryNotObserved(logger, store.GetType().Name);
        }

        // Immediate first pass: reclaim uploads that expired while the app was down.
        await _RunPassAsync(stoppingToken).ConfigureAwait(false);

        while (true)
        {
            // One delay per pass, not a PeriodicTimer: when a test moves a fake clock years ahead, a periodic timer
            // fires once for every interval the jump passed over, which stalls the caller. A delay fires once.
            await Task.Delay(options.Value.Interval, timeProvider, stoppingToken).ConfigureAwait(false);
            await _RunPassAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task _RunPassAsync(CancellationToken stoppingToken)
    {
        try
        {
            // Hold the claim for most of the interval so the other nodes skip their ticks in it, but not all of it,
            // so this node's own next pass is not refused by its still-live claim.
            var interval = options.Value.Interval;

            await using var claim = gate is not null
                ? await gate.TryClaimPassAsync(interval - (interval / 10), stoppingToken).ConfigureAwait(false)
                : null;

            if (gate is not null && claim is null)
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

    [LoggerMessage(EventId = 3260, Level = LogLevel.Information, Message = "Removed {Count} expired upload(s)")]
    private static partial void LogRemovedExpiredUploads(ILogger logger, int count);

    [LoggerMessage(
        EventId = 3309,
        Level = LogLevel.Error,
        Message = "An upload observer failed before the removal of expired upload {FileId}; the upload is kept and tried again on the next pass"
    )]
    private static partial void LogObserverFailed(ILogger logger, Exception exception, string fileId);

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
[ConfigurationSchema(SectionPath)]
public sealed class TusExpiredUploadsCleanupOptions
{
    /// <summary>
    /// The canonical configuration section path for TUS expired-uploads cleanup options
    /// (<c>Headless:Tus:ExpiredUploadsCleanup</c>).
    /// </summary>
    public const string SectionPath = "Headless:Tus:ExpiredUploadsCleanup";

    /// <summary>Whether this host runs the cleanup job.</summary>
    /// <remarks>
    /// Defaults to <see langword="true"/>. Turn it off on hosts that should not sweep the store, for example
    /// when a dedicated worker runs the job for the whole deployment.
    /// </remarks>
    public bool Enabled { get; set; } = true;

    /// <summary>How often expired uploads are removed.</summary>
    /// <remarks>
    /// Defaults to 5 minutes; must be between 1 ms and about 49.7 days (<c>4,294,967,294</c> ms). Each pass scans
    /// the store's uploads, so prefer a coarser interval for stores with many uploads. The expiration window itself
    /// is the upload endpoint's <see cref="TusUploadEndpointOptions.Expiration"/>, or
    /// <c>DefaultTusConfiguration.Expiration</c> on an endpoint mapped with tusdotnet's <c>MapTus</c>. In multi-node
    /// deployments every node runs its own loop against the same store. With <c>UseDistributedLocks</c> selected,
    /// the node that takes the cleanup lease runs the pass: on TTL-backed lock providers (such as Redis) it holds
    /// the lease for 90% of the interval (clamped below <see cref="int.MaxValue"/> ms) so the store is swept about
    /// once per interval across the cluster; on connection-scoped database lock providers (PostgreSQL, SQL Server)
    /// it releases the lock when the pass finishes so no database connection is leaked. Without it, every node
    /// sweeps once per interval: deletions are idempotent so this is safe, but the scan load multiplies and the logged
    /// removal counts are per-node.
    /// </remarks>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(5);
}

internal sealed class TusExpiredUploadsCleanupOptionsValidator : AbstractValidator<TusExpiredUploadsCleanupOptions>
{
    // Task.Delay truncates sub-millisecond waits to 0 ms (tight loop) and rejects delays above uint.MaxValue - 1 ms (~49.7 days).
    private static readonly TimeSpan _MinInterval = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan _MaxInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public TusExpiredUploadsCleanupOptionsValidator()
    {
        RuleFor(x => x.Interval)
            .GreaterThanOrEqualTo(_MinInterval)
            .LessThanOrEqualTo(_MaxInterval)
            .WithMessage("Interval must be between 1 ms and 4294967294 ms (~49.7 days).");
    }
}
