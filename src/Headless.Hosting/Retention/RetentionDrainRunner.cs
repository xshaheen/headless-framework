// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Checks;

namespace Headless.Hosting;

#pragma warning disable MA0048 // Companion batch step struct lives beside RetentionDrainRunner.

/// <summary>Outcome of a single batch iteration inside <see cref="RetentionDrainRunner"/>.</summary>
/// <param name="DeletedCount">Number of rows deleted in this batch.</param>
/// <param name="HasMoreCandidates">
/// <see langword="true"/> when the store returned a full batch of candidates so another iteration should run;
/// <see langword="false"/> when no further candidates remain.
/// </param>
/// <param name="FailedSideEffects">
/// Optional count of transient external cleanup failures (for example blob deletes) skipped during this batch.
/// </param>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct RetentionBatchStep(int DeletedCount, bool HasMoreCandidates, int FailedSideEffects = 0);

/// <summary>
/// Executes a bounded, monotonic-budgeted, fail-fast retention drain loop over a store-supplied single-batch delete
/// delegate.
/// </summary>
[PublicAPI]
public static class RetentionDrainRunner
{
    /// <summary>
    /// Drains batches via <paramref name="deleteBatchAsync"/> while each batch deletes at least
    /// <see cref="RetentionBatchOptions.BatchSize"/> rows, capped by
    /// <see cref="RetentionBatchOptions.MaxBatchesPerRun"/> and <see cref="RetentionBatchOptions.MaxRunDuration"/>.
    /// </summary>
    public static ValueTask<RetentionTargetResult> RunAsync(
        RetentionBatchOptions options,
        Func<int, CancellationToken, ValueTask<int>> deleteBatchAsync,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(options);
        Argument.IsNotNull(deleteBatchAsync);

        return RunAsync(
            options,
            async (batchSize, ct) =>
            {
                var deleted = await deleteBatchAsync(batchSize, ct).ConfigureAwait(false);
                return new RetentionBatchStep(deleted, HasMoreCandidates: deleted >= batchSize);
            },
            timeProvider,
            cancellationToken
        );
    }

    /// <summary>
    /// Drains batches via <paramref name="deleteBatchAsync"/> using the batching bounds on
    /// <see cref="RetentionPolicyOptions"/>.
    /// </summary>
    public static ValueTask<RetentionTargetResult> RunAsync(
        RetentionPolicyOptions options,
        Func<int, CancellationToken, ValueTask<int>> deleteBatchAsync,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(options);

        return RunAsync(options.ToBatchOptions(), deleteBatchAsync, timeProvider, cancellationToken);
    }

    /// <summary>
    /// Drains batches via <paramref name="executeBatchAsync"/> using the batching bounds on
    /// <see cref="RetentionPolicyOptions"/>.
    /// </summary>
    public static ValueTask<RetentionTargetResult> RunAsync(
        RetentionPolicyOptions options,
        Func<int, CancellationToken, ValueTask<RetentionBatchStep>> executeBatchAsync,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(options);

        return RunAsync(options.ToBatchOptions(), executeBatchAsync, timeProvider, cancellationToken);
    }

    /// <summary>
    /// Drains batches via <paramref name="executeBatchAsync"/> until a batch reports
    /// <see cref="RetentionBatchStep.HasMoreCandidates"/> is <see langword="false"/>, the batch count reaches
    /// <see cref="RetentionBatchOptions.MaxBatchesPerRun"/>, or monotonic elapsed time reaches
    /// <see cref="RetentionBatchOptions.MaxRunDuration"/>. Fails fast on any exception from the batch delegate.
    /// </summary>
    public static async ValueTask<RetentionTargetResult> RunAsync(
        RetentionBatchOptions options,
        Func<int, CancellationToken, ValueTask<RetentionBatchStep>> executeBatchAsync,
        TimeProvider? timeProvider = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(options);
        Argument.IsNotNull(executeBatchAsync);
        Argument.IsPositive(options.BatchSize, paramName: nameof(options));
        Argument.IsPositive(options.MaxBatchesPerRun, paramName: nameof(options));
        Argument.IsPositive(options.MaxRunDuration, paramName: nameof(options));

        var clock = timeProvider ?? TimeProvider.System;
        var startedAt = clock.GetTimestamp();

        var totalDeleted = 0;
        var totalFailedSideEffects = 0;
        var batchesExecuted = 0;
        var hasMore = false;

        for (var batch = 0; batch < options.MaxBatchesPerRun; batch++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (batch > 0 && clock.GetElapsedTime(startedAt) >= options.MaxRunDuration)
            {
                hasMore = true;
                break;
            }

            var step = await executeBatchAsync(options.BatchSize, cancellationToken).ConfigureAwait(false);
            totalDeleted += Math.Max(0, step.DeletedCount);
            totalFailedSideEffects += Math.Max(0, step.FailedSideEffects);
            batchesExecuted++;

            if (!step.HasMoreCandidates)
            {
                hasMore = false;
                break;
            }

            if (batch + 1 >= options.MaxBatchesPerRun || clock.GetElapsedTime(startedAt) >= options.MaxRunDuration)
            {
                hasMore = true;
                break;
            }
        }

        return new RetentionTargetResult
        {
            DeletedCount = totalDeleted,
            BatchesExecuted = batchesExecuted,
            HasMore = hasMore,
            FailedSideEffects = totalFailedSideEffects,
        };
    }
}
