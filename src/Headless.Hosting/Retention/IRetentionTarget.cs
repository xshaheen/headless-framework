// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

#pragma warning disable MA0048 // Companion result record lives beside IRetentionTarget.

/// <summary>
/// One operational persistence store that purges expired or terminal rows in bounded batches.
/// </summary>
/// <remarks>
/// Register targets with <c>IServiceCollection.AddRetentionTarget&lt;TTarget&gt;()</c>. Targets are resolved inside a
/// fresh service scope per run, so implementations may depend on scoped services.
/// </remarks>
public interface IRetentionTarget
{
    /// <summary>
    /// Gets the canonical dotted target identifier (for example <c>tabular.imports</c>, <c>notifications.sends</c>,
    /// or <c>authentication.sessions</c>).
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Gets a value indicating whether scheduled and <c>RunAllAsync</c> passes should execute this target.
    /// Explicit <see cref="IRetentionRunner.RunAsync"/> and <c>retention run -t &lt;name&gt;</c> calls still invoke
    /// <see cref="RunAsync"/> directly.
    /// </summary>
    bool IsEnabled { get; }

    /// <summary>Runs one bounded retention pass for this target.</summary>
    /// <param name="cancellationToken">Cancels the retention pass.</param>
    /// <returns>Counts of rows deleted, batches executed, and whether more eligible rows remain.</returns>
    ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken);
}

/// <summary>Counts returned by a single <see cref="IRetentionTarget.RunAsync"/> pass.</summary>
public sealed record RetentionTargetResult
{
    /// <summary>An empty pass result representing zero deletions and no remaining work.</summary>
    public static RetentionTargetResult Empty { get; } =
        new()
        {
            DeletedCount = 0,
            BatchesExecuted = 0,
            HasMore = false,
        };

    /// <summary>
    /// Gets the total number of rows deleted by this pass. Rows that went with a dropped partition are not counted:
    /// see <see cref="DroppedPartitionCount"/>.
    /// </summary>
    public required int DeletedCount { get; init; }

    /// <summary>Gets the number of bounded delete batches executed during this pass.</summary>
    public required int BatchesExecuted { get; init; }

    /// <summary>
    /// Gets a value indicating whether the pass stopped due to its batch or duration cap while more eligible rows may
    /// still remain for a subsequent pass.
    /// </summary>
    public required bool HasMore { get; init; }

    /// <summary>
    /// Gets the number of external side-effect cleanups (such as staged blob deletions) that failed transiently and
    /// caused their rows to be skipped for retry on a future pass.
    /// </summary>
    public int FailedSideEffects { get; init; }

    /// <summary>
    /// Gets the number of whole table partitions dropped by this pass, by a target that enforces retention on a
    /// partitioned table.
    /// </summary>
    public int DroppedPartitionCount { get; init; }
}
