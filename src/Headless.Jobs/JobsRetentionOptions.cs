// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Jobs;

/// <summary>
/// Configures how long the store keeps finished runs before a background sweep deletes them. Every window is
/// <see langword="null"/> by default, so nothing is deleted until the application opts in.
/// </summary>
/// <remarks>
/// A window counts from the instant a run finished, on the store's clock. The sweep never deletes a keyed time job, a
/// workflow's rows, a chain with a member that is unfinished or still inside its own window, or the newest started or
/// finished run of a cron definition. Workflows keep their own retention, set through <c>SetWorkflowRetention</c>.
/// </remarks>
[PublicAPI]
public sealed class JobsRetentionOptions
{
    /// <summary>
    /// Gets or sets how long a run that ended without failing is kept: <see cref="JobStatus.Succeeded"/>,
    /// <see cref="JobStatus.DueDone"/>, <see cref="JobStatus.Cancelled"/>, or <see cref="JobStatus.Skipped"/>.
    /// <see langword="null"/>, the default, keeps those runs forever. Cron occurrences follow
    /// <see cref="CronOccurrenceSucceeded"/> instead when it is set.
    /// </summary>
    public TimeSpan? Succeeded { get; set; }

    /// <summary>
    /// Gets or sets how long a <see cref="JobStatus.Failed"/> run is kept. <see langword="null"/>, the default, keeps
    /// failed runs forever. Cron occurrences follow <see cref="CronOccurrenceFailed"/> instead when it is set.
    /// </summary>
    public TimeSpan? Failed { get; set; }

    /// <summary>
    /// Gets or sets how long a cron occurrence that ended in a status <see cref="Succeeded"/> covers is kept.
    /// <see langword="null"/>, the default, applies <see cref="Succeeded"/>.
    /// </summary>
    public TimeSpan? CronOccurrenceSucceeded { get; set; }

    /// <summary>
    /// Gets or sets how long a <see cref="JobStatus.Failed"/> cron occurrence is kept. <see langword="null"/>, the
    /// default, applies <see cref="Failed"/>.
    /// </summary>
    public TimeSpan? CronOccurrenceFailed { get; set; }

    internal bool IsEnabled =>
        Succeeded is not null
        || Failed is not null
        || CronOccurrenceSucceeded is not null
        || CronOccurrenceFailed is not null;
}

internal sealed class JobsRetentionOptionsValidator : AbstractValidator<JobsRetentionOptions>
{
    // Far past any real policy, and small enough that subtracting it from the current time never leaves the range of
    // DateTimeOffset.
    internal static readonly TimeSpan MaxRetention = TimeSpan.FromDays(36_500);

    public JobsRetentionOptionsValidator()
    {
        RuleFor(x => x.Succeeded).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(MaxRetention);
        RuleFor(x => x.Failed).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(MaxRetention);
        RuleFor(x => x.CronOccurrenceSucceeded).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(MaxRetention);
        RuleFor(x => x.CronOccurrenceFailed).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(MaxRetention);
    }
}
