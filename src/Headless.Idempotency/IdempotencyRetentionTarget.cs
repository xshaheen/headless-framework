// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Idempotency;

/// <summary>
/// Registers idempotency retention with <see cref="IRetentionRunner"/>. Enabled for scheduled <c>RunAllAsync</c> passes
/// only when the backing store deletes expired records and the built-in background loop
/// (<see cref="IdempotentOperationsOptions.PurgeInterval"/>) is disabled; explicit <c>RunAsync("idempotency.records")</c>
/// calls still run on demand.
/// </summary>
internal sealed class IdempotencyRetentionTarget(
    IIdempotencyRecordStore store,
    IOptionsMonitor<IdempotentOperationsOptions> options,
    TimeProvider timeProvider
) : IRetentionTarget
{
    public const string TargetName = "idempotency.records";

    public string Name => TargetName;

    public bool IsEnabled => (store.Info?.PurgeDeletesRecords ?? true) && options.CurrentValue.PurgeInterval is null;

    public ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        if (store.Info is { PurgeDeletesRecords: false })
        {
            return ValueTask.FromResult(RetentionTargetResult.Empty);
        }

        var current = options.CurrentValue;
        return RetentionDrainRunner.RunAsync(
            current.Retention,
            (batchSize, ct) => store.PurgeAsync(TimeSpan.Zero, batchSize, ct),
            timeProvider,
            cancellationToken
        );
    }
}
