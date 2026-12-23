// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;

namespace Headless.Jobs;

/// <summary>One bounded pass that deletes finished runs past their retention window.</summary>
[PublicAPI]
public sealed record FinishedJobPurgeRequest
{
    /// <summary>
    /// How long to keep a run that ended <see cref="JobStatus.Succeeded"/>, <see cref="JobStatus.DueDone"/>,
    /// <see cref="JobStatus.Cancelled"/>, or <see cref="JobStatus.Skipped"/>. <see langword="null"/> keeps them all.
    /// Cron occurrences follow <see cref="CronOccurrenceSucceededRetention"/> instead when it is set.
    /// </summary>
    public TimeSpan? SucceededRetention { get; init; }

    /// <summary>
    /// How long to keep a run that ended <see cref="JobStatus.Failed"/>. <see langword="null"/> keeps them all. Cron
    /// occurrences follow <see cref="CronOccurrenceFailedRetention"/> instead when it is set.
    /// </summary>
    public TimeSpan? FailedRetention { get; init; }

    /// <summary>
    /// How long to keep a cron occurrence that ended in a status <see cref="SucceededRetention"/> covers.
    /// <see langword="null"/> applies <see cref="SucceededRetention"/>.
    /// </summary>
    public TimeSpan? CronOccurrenceSucceededRetention { get; init; }

    /// <summary>
    /// How long to keep a cron occurrence that ended <see cref="JobStatus.Failed"/>. <see langword="null"/> applies
    /// <see cref="FailedRetention"/>.
    /// </summary>
    public TimeSpan? CronOccurrenceFailedRetention { get; init; }

    /// <summary>
    /// The most time-job chains, or the most cron occurrences, one transaction deletes. A time job without children
    /// counts as one chain, and a chain is always deleted whole, whatever its size.
    /// </summary>
    public required int MaxBatchSize { get; init; }

    /// <summary>
    /// How many full batches of time-job chains, and separately of cron occurrences, one pass deletes at most. Later
    /// passes delete what is left.
    /// </summary>
    public required int MaxBatches { get; init; }
}

/// <summary>Result of one bounded finished-run purge pass.</summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct FinishedJobPurgeResult
{
    /// <summary>Number of time-job rows deleted, chain descendants included.</summary>
    public int PurgedTimeJobs { get; init; }

    /// <summary>Number of cron occurrence rows deleted.</summary>
    public int PurgedCronJobOccurrences { get; init; }
}
