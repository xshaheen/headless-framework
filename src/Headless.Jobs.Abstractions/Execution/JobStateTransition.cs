// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Represents a persisted job row status transition reported after the storage write committed.
/// </summary>
[PublicAPI]
public sealed record JobStateTransition
{
    /// <summary>The identifier of the time job or cron occurrence row whose status changed.</summary>
    public required Guid JobId { get; init; }

    /// <summary>Whether the row is a time job or a cron occurrence.</summary>
    public required JobType Type { get; init; }

    /// <summary>
    /// The parent cron job definition identifier for a <see cref="JobType.CronJobOccurrence"/>,
    /// or the parent time job identifier for a chained <see cref="JobType.TimeJob"/>; otherwise <see langword="null"/>.
    /// </summary>
    public Guid? ParentId { get; init; }

    /// <summary>The registered job function name, when known.</summary>
    public string? FunctionName { get; init; }

    /// <summary>The persisted <see cref="JobStatus"/> written to storage.</summary>
    public required JobStatus Status { get; init; }

    /// <summary>
    /// <see langword="true"/> when <see cref="Status"/> is a terminal status
    /// (<see cref="JobStatus.Succeeded"/>, <see cref="JobStatus.DueDone"/>,
    /// <see cref="JobStatus.Failed"/>, <see cref="JobStatus.Cancelled"/>, or <see cref="JobStatus.Skipped"/>).
    /// </summary>
    public bool IsTerminal =>
        Status
            is JobStatus.Succeeded
                or JobStatus.DueDone
                or JobStatus.Failed
                or JobStatus.Cancelled
                or JobStatus.Skipped;

    /// <summary>The persisted retry count at the time of the transition.</summary>
    public int RetryCount { get; init; }

    /// <summary>The persisted exception details, if the transition recorded a failure or skip reason.</summary>
    public string? ExceptionDetails { get; init; }

    /// <summary>The timestamp when the transition was observed, from the host's <see cref="TimeProvider"/>.</summary>
    public required DateTimeOffset ObservedAt { get; init; }
}
