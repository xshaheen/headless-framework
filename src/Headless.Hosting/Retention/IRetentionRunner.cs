// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Hosting;

#pragma warning disable MA0048 // Companion summary, outcome, and status types live beside IRetentionRunner.

/// <summary>
/// Runs registered <see cref="IRetentionTarget"/> instances with per-target fault isolation, count-only structured
/// logging, and zero-PII OpenTelemetry metrics.
/// </summary>
public interface IRetentionRunner
{
    /// <summary>
    /// Lists every registered retention target and whether it is currently enabled for scheduled runs.
    /// </summary>
    /// <param name="cancellationToken">Cancels the listing.</param>
    /// <returns>Descriptors for all registered targets in registration order.</returns>
    ValueTask<IReadOnlyList<RetentionTargetInfo>> ListTargetsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs every registered retention target whose <see cref="IRetentionTarget.IsEnabled"/> is <see langword="true"/>,
    /// isolating exceptions per target so one unavailable store never blocks the others.
    /// </summary>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>Per-target outcomes and total elapsed duration.</returns>
    ValueTask<RetentionRunSummary> RunAllAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a single named retention target directly, regardless of its <see cref="IRetentionTarget.IsEnabled"/> flag.
    /// </summary>
    /// <param name="targetName">The target's <see cref="IRetentionTarget.Name"/> (matched case-insensitively).</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    /// <returns>The target's outcome.</returns>
    /// <exception cref="ArgumentException"><paramref name="targetName"/> is empty or no target matches it.</exception>
    ValueTask<RetentionTargetOutcome> RunAsync(string targetName, CancellationToken cancellationToken = default);
}

/// <summary>Static descriptor of a registered <see cref="IRetentionTarget"/>.</summary>
public sealed record RetentionTargetInfo
{
    /// <summary>Gets the target's canonical name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets whether the target is enabled for scheduled <see cref="IRetentionRunner.RunAllAsync"/> runs.</summary>
    public required bool IsEnabled { get; init; }
}

/// <summary>Execution status of one retention target pass.</summary>
public enum RetentionTargetStatus
{
    /// <summary>The target completed its bounded pass without throwing.</summary>
    Succeeded = 0,

    /// <summary>The target was skipped during <see cref="IRetentionRunner.RunAllAsync"/> because it is disabled.</summary>
    Skipped = 1,

    /// <summary>The target threw an unexpected exception; remaining targets still ran.</summary>
    Failed = 2,
}

/// <summary>Outcome recorded for one <see cref="IRetentionTarget"/> pass.</summary>
public sealed record RetentionTargetOutcome
{
    /// <summary>Gets the target's canonical name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the pass status.</summary>
    public required RetentionTargetStatus Status { get; init; }

    /// <summary>
    /// Gets the total rows deleted by this pass, without the rows of the partitions in
    /// <see cref="DroppedPartitionCount"/>.
    /// </summary>
    public int DeletedCount { get; init; }

    /// <summary>Gets the number of batches executed.</summary>
    public int BatchesExecuted { get; init; }

    /// <summary>Gets whether more eligible rows may remain for a future pass.</summary>
    public bool HasMore { get; init; }

    /// <summary>Gets the number of transient external side-effect cleanup failures.</summary>
    public int FailedSideEffects { get; init; }

    /// <summary>Gets the number of whole table partitions dropped by this pass.</summary>
    public int DroppedPartitionCount { get; init; }

    /// <summary>Gets the monotonic wall duration of the pass.</summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>Gets the exception when <see cref="Status"/> is <see cref="RetentionTargetStatus.Failed"/>.</summary>
    public Exception? Error { get; init; }
}

/// <summary>Aggregate summary returned by <see cref="IRetentionRunner.RunAllAsync"/>.</summary>
public sealed record RetentionRunSummary
{
    /// <summary>Gets the individual outcomes for all registered targets.</summary>
    public required IReadOnlyList<RetentionTargetOutcome> Outcomes { get; init; }

    /// <summary>Gets the total monotonic duration of the run across all targets.</summary>
    public required TimeSpan TotalDuration { get; init; }

    /// <summary>Gets the sum of rows deleted across all targets.</summary>
    public int TotalDeletedCount => Outcomes.Sum(static outcome => outcome.DeletedCount);

    /// <summary>Gets a value indicating whether any target failed during this run.</summary>
    public bool HasFailures => Outcomes.Any(static outcome => outcome.Status == RetentionTargetStatus.Failed);
}
