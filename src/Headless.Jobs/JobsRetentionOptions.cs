// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Hosting;
using NCrontab;

namespace Headless.Jobs;

/// <summary>
/// Configures how long the store keeps finished runs before a background sweep deletes them, the batching limits for
/// finished-run sweeps, and the built-in <see cref="RetentionJobName"/> recurring job that runs registered
/// <see cref="IRetentionTarget"/> instances. Every finished-run window is <see langword="null"/> by default, so no
/// finished job rows are deleted until the application opts in.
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
    /// Canonical job identity of the built-in recurring job that executes registered
    /// <see cref="IRetentionTarget"/> instances through <see cref="IRetentionRunner"/>.
    /// </summary>
    public const string RetentionJobName = "headless.retention";

    /// <summary>Default six-field cron schedule for <see cref="RetentionJobName"/> (hourly at minute 0).</summary>
    public const string DefaultScheduleCron = "0 0 * * * *";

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

    /// <summary>
    /// Gets or sets the maximum number of finished job rows deleted per database batch. Defaults to 500. Range: 1 to
    /// 4,000.
    /// </summary>
    public int BatchSize { get; set; } = RetentionBatchOptions.DefaultBatchSize;

    /// <summary>
    /// Gets or sets the maximum number of consecutive delete batches executed per finished-run retention pass. Defaults
    /// to 20. Range: 1 to 1,000.
    /// </summary>
    public int MaxBatchesPerRun { get; set; } = RetentionBatchOptions.DefaultMaxBatchesPerRun;

    /// <summary>
    /// Gets or sets the six-field cron expression (including seconds) used when seeding the built-in
    /// <see cref="RetentionJobName"/> job. Defaults to <see cref="DefaultScheduleCron"/> (<c>"0 0 * * * *"</c>).
    /// </summary>
    public string ScheduleCron { get; set; } = DefaultScheduleCron;

    /// <summary>
    /// Gets or sets whether <c>AddHeadlessJobs</c> registers the built-in <see cref="RetentionJobName"/> cron job when
    /// one or more <see cref="IRetentionTarget"/> instances are registered in DI. Defaults to <see langword="true"/>.
    /// </summary>
    public bool EnableRetentionJob { get; set; } = true;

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
    internal static readonly TimeSpan MaxRetention = RetentionBatchOptions.MaxRetentionWindow;

    private static readonly CrontabSchedule.ParseOptions _CronParseOptions = new() { IncludingSeconds = true };

    public JobsRetentionOptionsValidator()
    {
        RuleFor(x => x.Succeeded).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(MaxRetention);
        RuleFor(x => x.Failed).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(MaxRetention);
        RuleFor(x => x.CronOccurrenceSucceeded).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(MaxRetention);
        RuleFor(x => x.CronOccurrenceFailed).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(MaxRetention);
        RuleFor(x => x.BatchSize).InclusiveBetween(1, RetentionBatchOptions.MaxBatchSize);
        RuleFor(x => x.MaxBatchesPerRun).InclusiveBetween(1, RetentionBatchOptions.MaxBatchesPerRunLimit);
        RuleFor(x => x.ScheduleCron)
            .NotEmpty()
            .Must(static cron => CrontabSchedule.TryParse(cron, _CronParseOptions) is not null)
            .WithMessage("ScheduleCron must be a valid six-field cron expression (including seconds).")
            .When(static x => x.EnableRetentionJob);
    }
}
