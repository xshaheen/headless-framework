// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Fencing;

/// <summary>
/// Registers opt-in per-kind ended-lease retention with <see cref="IRetentionRunner"/> under target name
/// <c>fencing.leases</c>. Disabled while <see cref="FencingRetentionOptions.KindWindows"/> is empty; never attaches
/// user-defined kind names to telemetry tags.
/// </summary>
internal sealed class FencingRetentionTarget(
    ILeaseStore store,
    IOptionsMonitor<FencingOptions> options,
    TimeProvider timeProvider
) : IRetentionTarget
{
    public const string TargetName = "fencing.leases";

    public string Name => TargetName;

    public bool IsEnabled => options.CurrentValue.Retention.KindWindows.Count > 0;

    public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        var retention = options.CurrentValue.Retention;
        if (retention.KindWindows.Count == 0)
        {
            return RetentionTargetResult.Empty;
        }

        var batchOptions = retention.ToBatchOptions();
        var totalDeleted = 0;
        var totalBatches = 0;
        var hasMore = false;
        var startedAt = timeProvider.GetTimestamp();

        foreach (var (kind, window) in retention.KindWindows.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var remainingBatches = batchOptions.MaxBatchesPerRun - totalBatches;
            var remainingDuration = batchOptions.MaxRunDuration - timeProvider.GetElapsedTime(startedAt);

            if (remainingBatches <= 0 || remainingDuration <= TimeSpan.Zero)
            {
                hasMore = true;
                break;
            }

            var storedKind = LeaseRequestResolver.ResolveKind(kind);
            var perKindBudget = new RetentionBatchOptions
            {
                BatchSize = batchOptions.BatchSize,
                MaxBatchesPerRun = remainingBatches,
                MaxRunDuration = remainingDuration,
            };

            var kindResult = await RetentionDrainRunner
                .RunAsync(
                    perKindBudget,
                    (batchSize, ct) => store.PurgeBatchAsync(storedKind, window, batchSize, ct),
                    timeProvider,
                    cancellationToken
                )
                .ConfigureAwait(false);

            totalDeleted += kindResult.DeletedCount;
            totalBatches += kindResult.BatchesExecuted;
            if (kindResult.HasMore)
            {
                hasMore = true;
            }
        }

        return new RetentionTargetResult
        {
            DeletedCount = totalDeleted,
            BatchesExecuted = totalBatches,
            HasMore = hasMore,
        };
    }
}
