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
            return;
        }

        try
        {
            var deleted = await SweepAsync(cancellationToken).ConfigureAwait(false);
            duty.RecordProgress();

            if (deleted > 0)
            {
                LogBodiesDeleted(logger, deleted, claimCheck.Container);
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

    /// <summary>Lists every page of the claim prefix and deletes the bodies older than the retention.</summary>
    /// <returns>How many bodies were deleted.</returns>
    internal async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var storage = claimCheck.Storage;
        var container = claimCheck.Container;
        var retention = options.Value.Retention;
        var now = timeProvider.GetUtcNow();
        var deleted = 0;
        string? continuationToken = null;

        do
        {
            var page = await storage
                .ListAsync(
                    new BlobQuery(container, ClaimCheckBlobPath.Prefix, _PageSize, continuationToken),
                    cancellationToken
                )
                .ConfigureAwait(false);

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
                deleted += results.Count(static result => result.Result is { IsSuccess: true, Value: true });
            }

            continuationToken = page.ContinuationToken;
        } while (continuationToken is not null);

        return deleted;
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
}
