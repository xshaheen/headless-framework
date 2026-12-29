// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Blobs;
using Headless.Coordination;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.ClaimCheck.Internal;

/// <summary>
/// Deletes claimed bodies older than the retention, once per cleanup interval, on the one host of the cluster that
/// holds the duty.
/// </summary>
/// <remarks>
/// <para>
/// A pass lists only the <c>headless-claim-check/</c> prefix and deletes only blobs with the claim layout, so other data
/// in the container is never touched. A blob's age is its creation time, or its last write when the store reports no
/// creation time; a blob whose store reports neither is kept.
/// </para>
/// <para>
/// The first pass runs one interval after start, not at start: starting does only what serving needs, and a host that
/// restarts often would otherwise list the container on every start.
/// </para>
/// </remarks>
internal sealed partial class ClaimCheckCleanupService(
    BlobMessageClaimCheck claimCheck,
    IOptions<ClaimCheckOptions> options,
    TimeProvider timeProvider,
    ILogger<ClaimCheckCleanupService> logger,
    IClusterDutyElection? election = null
) : BackgroundService
{
    /// <summary>The duty name prefix; the container completes it, so apps with different containers never compete.</summary>
    internal const string DutyPrefix = "messaging.claim-check:";

    private const int _PageSize = 500;
    private const int _MaxConsecutiveFailedPages = 5;

    private string? _continuationToken;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Cleanup.Enabled)
        {
            LogCleanupDisabled(logger);
            return;
        }

        using var duty = (election ?? new LocalClusterDutyElection()).Declare(
            DutyPrefix + settings.Container,
            settings.Cleanup.Interval
        );
        using var timer = new PeriodicTimer(settings.Cleanup.Interval, timeProvider);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await RunPassAsync(duty, stoppingToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one pass when this host holds <paramref name="duty"/>; a failed pass is logged and left to the next.</summary>
    internal async Task RunPassAsync(IClusterDuty duty, CancellationToken cancellationToken)
    {
        if (!duty.ShouldRun())
        {
            _continuationToken = null;
            return;
        }

        try
        {
            var sweep = await SweepAsync(cancellationToken).ConfigureAwait(false);

            if (sweep.Failed > 0)
            {
                LogDeletesFailed(logger, sweep.FirstFailure, sweep.Failed, claimCheck.Container);
            }

            // A pass whose every delete failed made no progress, so it is recorded like a pass that threw: a host
            // stuck on it reads as stalled.
            if (sweep.Failed == 0 || sweep.Deleted > 0)
            {
                duty.RecordProgress();
            }

            if (sweep.Deleted > 0)
            {
                LogBodiesDeleted(logger, sweep.Deleted, claimCheck.Container);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // A failed pass must not end the loop; the next interval tries again.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogPassFailed(logger, exception, claimCheck.Container);
        }
    }

    /// <summary>
    /// Lists up to <see cref="ClaimCheckCleanupOptions.MaxBatchesPerRun"/> pages of the claim prefix within
    /// <see cref="ClaimCheckCleanupOptions.MaxRunDuration"/>, deleting bodies older than the retention and stopping
    /// early if consecutive pages fail every delete.
    /// </summary>
    /// <returns>How many bodies were deleted, how many deletes the store refused, and the first refusal.</returns>
    internal async Task<ClaimCheckSweep> SweepAsync(CancellationToken cancellationToken)
    {
        var storage = claimCheck.Storage;
        var container = claimCheck.Container;
        var settings = options.Value;
        var retention = settings.Retention;
        var maxBatches = settings.Cleanup.MaxBatchesPerRun;
        var maxRunDuration = settings.Cleanup.MaxRunDuration;
        var now = timeProvider.GetUtcNow();
        var startedAt = timeProvider.GetTimestamp();
        var deleted = 0;
        var failed = 0;
        var pagesListed = 0;
        var consecutiveFailedPages = 0;
        Exception? firstFailure = null;
        var continuationToken = _continuationToken;

        do
        {
            if (pagesListed > 0 && timeProvider.GetElapsedTime(startedAt) >= maxRunDuration)
            {
                break;
            }

            BlobPage page;
            try
            {
                page = await storage
                    .ListAsync(
                        new BlobQuery(container, ClaimCheckBlobPath.Prefix, _PageSize, continuationToken),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch
            {
                _continuationToken = null;
                throw;
            }

            pagesListed++;
            continuationToken = page.ContinuationToken;
            _continuationToken = continuationToken;

            var expired = page
                .Items.Where(blob =>
                    ClaimCheckBlobPath.IsClaimPath(blob.BlobKey) && AgeOf(blob, now) is { } age && age > retention
                )
                .Select(static blob => blob.BlobKey)
                .ToList();

            if (expired.Count > 0)
            {
                var results = await storage
                    .BulkDeleteAsync(container, expired, cancellationToken)
                    .ConfigureAwait(false);

                var pageDeleted = 0;
                var pageFailed = 0;
                foreach (var result in results)
                {
                    if (result.IsFailed)
                    {
                        failed++;
                        pageFailed++;
                        firstFailure ??= result.Exception;
                    }
                    else if (result.Outcome is BlobBulkOutcome.Succeeded)
                    {
                        deleted++;
                        pageDeleted++;
                    }
                }

                if (pageDeleted > 0)
                {
                    consecutiveFailedPages = 0;
                }
                else if (pageFailed > 0)
                {
                    consecutiveFailedPages++;
                    if (consecutiveFailedPages >= _MaxConsecutiveFailedPages)
                    {
                        break;
                    }
                }
            }
        } while (continuationToken is not null && pagesListed < maxBatches);

        return new ClaimCheckSweep(deleted, failed, firstFailure);
    }

    /// <summary>
    /// Returns how old <paramref name="blob"/> is at <paramref name="now"/>, or <see langword="null"/> when its store
    /// reports neither a creation time nor a last write.
    /// </summary>
    internal static TimeSpan? AgeOf(BlobInfo blob, DateTimeOffset now)
    {
        var written = blob.Created != DateTimeOffset.MinValue ? blob.Created : blob.Modified;
        return written == DateTimeOffset.MinValue ? null : now - written.ToUniversalTime();
    }

    [LoggerMessage(
        EventId = 4300,
        EventName = "ClaimCheckCleanupDisabled",
        Level = LogLevel.Information,
        Message = "Claim-check cleanup is disabled; claimed bodies are deleted only by the store's lifecycle rules"
    )]
    private static partial void LogCleanupDisabled(ILogger logger);

    [LoggerMessage(
        EventId = 4301,
        EventName = "ClaimCheckBodiesDeleted",
        Level = LogLevel.Information,
        Message = "Claim-check cleanup deleted {Count} expired bodies from container {Container}"
    )]
    private static partial void LogBodiesDeleted(ILogger logger, int count, string container);

    [LoggerMessage(
        EventId = 4302,
        EventName = "ClaimCheckCleanupFailed",
        Level = LogLevel.Warning,
        Message = "A claim-check cleanup pass over container {Container} failed; the next interval tries again"
    )]
    private static partial void LogPassFailed(ILogger logger, Exception exception, string container);

    [LoggerMessage(
        EventId = 4303,
        EventName = "ClaimCheckDeletesFailed",
        Level = LogLevel.Warning,
        Message = "Claim-check cleanup could not delete {Count} expired bodies from container {Container}; the next interval tries again"
    )]
    private static partial void LogDeletesFailed(ILogger logger, Exception? exception, int count, string container);
}

/// <summary>What one cleanup pass did.</summary>
/// <param name="Deleted">How many expired bodies were deleted.</param>
/// <param name="Failed">How many deletes the store refused.</param>
/// <param name="FirstFailure">The first refusal's exception, or <see langword="null"/> when none failed.</param>
internal readonly record struct ClaimCheckSweep(int Deleted, int Failed, Exception? FirstFailure);
