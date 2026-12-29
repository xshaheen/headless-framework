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
    TimeProvider timeProvider,
    FencingRetentionCursor? cursor = null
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
        var sortedKinds = retention
            .KindWindows.OrderBy(static kvp => kvp.Key, StringComparer.Ordinal)
            .Select(static kvp => (StoredKind: LeaseRequestResolver.ResolveKind(kvp.Key), Window: kvp.Value))
            .ToList();

        var startOffset = cursor?.NextStart(sortedKinds.Count) ?? 0;
        var activeKinds = new List<(string StoredKind, TimeSpan Window)>(sortedKinds.Count);
        for (var i = 0; i < sortedKinds.Count; i++)
        {
            activeKinds.Add(sortedKinds[(startOffset + i) % sortedKinds.Count]);
        }

        var totalDeleted = 0;
        var totalBatches = 0;
        var hasMore = false;
        var startedAt = timeProvider.GetTimestamp();

        // Round-robin across configured kinds so a high-volume kind never starves later kinds within one pass budget.
        while (activeKinds.Count > 0)
        {
            for (var i = 0; i < activeKinds.Count; )
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (
                    totalBatches >= batchOptions.MaxBatchesPerRun
                    || timeProvider.GetElapsedTime(startedAt) >= batchOptions.MaxRunDuration
                )
                {
                    hasMore = true;
                    return new RetentionTargetResult
                    {
                        DeletedCount = totalDeleted,
                        BatchesExecuted = totalBatches,
                        HasMore = hasMore,
                    };
                }

                var (storedKind, window) = activeKinds[i];
                var deleted = await store
                    .PurgeBatchAsync(storedKind, window, batchOptions.BatchSize, cancellationToken)
                    .ConfigureAwait(false);

                totalDeleted += deleted;
                totalBatches++;

                if (deleted < batchOptions.BatchSize)
                {
                    activeKinds.RemoveAt(i);
                }
                else
                {
                    i++;
                }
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

/// <summary>Tracks cross-pass round-robin start rotation across transient <see cref="FencingRetentionTarget"/> invocations.</summary>
internal sealed class FencingRetentionCursor
{
    private int _offset;

    public int NextStart(int count) => (int)((uint)(Interlocked.Increment(ref _offset) - 1) % (uint)count);
}
