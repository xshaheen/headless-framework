// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Idempotency;

/// <summary>
/// Deletes idempotency records past their retention, and whose lease is no longer live, on a fixed interval using
/// bounded <see cref="RetentionDrainRunner"/> passes and single-host <see cref="IClusterDutyElection"/> for shared
/// stores. Idle on a fixed re-check cadence while <see cref="IdempotentOperationsOptions.PurgeInterval"/> is
/// <see langword="null"/>, so a reload back to a value resumes purging without restarting the host.
/// </summary>
/// <remarks>
/// A record carries its own lease, so deleting the record row is the whole purge. A failed run is logged and retried
/// at the next interval rather than stopping the host.
/// </remarks>
internal sealed partial class IdempotencyRetentionService(
    IIdempotencyRecordStore store,
    IOptionsMonitor<IdempotentOperationsOptions> options,
    TimeProvider timeProvider,
    ILogger<IdempotencyRetentionService> logger,
    IClusterDutyElection? dutyElection = null,
    IRetentionRunner? retentionRunner = null
) : BackgroundService
{
    internal const string RetentionDuty = "idempotency.retention";

    // How often a disabled purge re-checks IdempotentOperationsOptions.PurgeInterval for a reload back to a value.
    // Fixed rather than configurable: it only bounds how long a reload takes to resume purging, not a purge itself.
    private static readonly TimeSpan _DisabledRecheckInterval = TimeSpan.FromMinutes(1);

    // Only shared stores (non-null Location) coordinate across replicas; process-local stores (InMemory) always purge
    // locally on every host even when cluster coordination is registered for another subsystem.
    private readonly IClusterDutyElection _dutyElection =
        store.Info?.Location is not null && dutyElection is not null ? dutyElection : new LocalClusterDutyElection();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (store.Info is { PurgeDeletesRecords: false })
        {
            return;
        }

        IClusterDuty? duty = null;
        TimeSpan? dutyInterval = null;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var waited = false;

                try
                {
                    // Read inside try on every round so an invalid runtime config reload logs and backs off instead of
                    // crashing the hosted service.
                    var current = options.CurrentValue;
                    var interval = current.UseRetentionRunner ? null : current.PurgeInterval;

                    if (interval is null || interval.Value <= TimeSpan.Zero)
                    {
                        duty?.Dispose();
                        duty = null;
                        dutyInterval = null;

                        // Disabled for now, not forever: re-checking on a fixed cadence lets a reload back to a value
                        // resume purging without restarting the host, rather than ending this hosted service for good.
                        await Task.Delay(_DisabledRecheckInterval, timeProvider, stoppingToken).ConfigureAwait(false);
                        continue;
                    }

                    if (duty is null || dutyInterval != interval.Value)
                    {
                        duty?.Dispose();
                        duty = null;
                        dutyInterval = null;
                        duty = _dutyElection.Declare(RetentionDuty, interval.Value);
                        dutyInterval = interval.Value;
                    }

                    // Waits first: at startup the provider's storage initializer may not have created the table yet.
                    // Chunked so an unvalidated runtime reload above the .NET timer ceiling (~49.71 days) never throws.
                    await _DelayAsync(interval.Value, timeProvider, stoppingToken).ConfigureAwait(false);
                    waited = true;

                    if (!duty.ShouldRun())
                    {
                        continue;
                    }

                    if (await _PurgeAsync(stoppingToken).ConfigureAwait(false))
                    {
                        duty.RecordProgress();
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
#pragma warning disable CA1031 // Background retention service logs transient store failures and retries next interval.
                catch (Exception e)
#pragma warning restore CA1031
                {
                    LogPurgeFailed(logger, e);

                    if (!waited)
                    {
                        try
                        {
                            await Task.Delay(_DisabledRecheckInterval, timeProvider, stoppingToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                        {
                            return;
                        }
                    }
                }
            }
        }
        finally
        {
            duty?.Dispose();
        }
    }

    private static async Task _DelayAsync(
        TimeSpan duration,
        TimeProvider timeProvider,
        CancellationToken cancellationToken
    )
    {
        var remaining = duration;

        while (remaining > TimeSpan.Zero)
        {
            var chunk =
                remaining > IdempotentOperationsOptions.MaxPurgeInterval
                    ? IdempotentOperationsOptions.MaxPurgeInterval
                    : remaining;
            await Task.Delay(chunk, timeProvider, cancellationToken).ConfigureAwait(false);
            remaining -= chunk;
        }
    }

    private async Task<bool> _PurgeAsync(CancellationToken cancellationToken)
    {
        if (retentionRunner is not null)
        {
            var outcome = await retentionRunner
                .RunAsync(IdempotencyRetentionTarget.TargetName, cancellationToken)
                .ConfigureAwait(false);

            if (outcome.Status != RetentionTargetStatus.Succeeded)
            {
                return false;
            }

            LogPurged(logger, outcome.DeletedCount, outcome.BatchesExecuted, outcome.HasMore);
            return true;
        }

        var current = options.CurrentValue;
        var result = await RetentionDrainRunner
            .RunAsync(
                current.Retention.ToBatchOptions(),
                (batchSize, ct) => store.PurgeAsync(TimeSpan.Zero, batchSize, ct),
                timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);

        LogPurged(logger, result.DeletedCount, result.BatchesExecuted, result.HasMore);
        return true;
    }

    [LoggerMessage(
        EventId = 1,
        EventName = "IdempotencyPurged",
        Level = LogLevel.Debug,
        Message = "Idempotency retention purge deleted {RecordCount} records across {BatchesExecuted} batch(es) (hasMore={HasMore})"
    )]
    private static partial void LogPurged(ILogger logger, int recordCount, int batchesExecuted, bool hasMore);

    [LoggerMessage(
        EventId = 2,
        EventName = "IdempotencyPurgeFailed",
        Level = LogLevel.Error,
        Message = "Idempotency retention purge failed; retrying at the next interval"
    )]
    private static partial void LogPurgeFailed(ILogger logger, Exception exception);
}
