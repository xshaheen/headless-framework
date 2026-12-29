// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Hosting;
using Headless.Sql;

namespace Headless.Fencing;

#pragma warning disable MA0048 // Companion retention options and validators live alongside FencingOptions.

/// <summary>The bounds every grant and renewal duration must fall within, and when a takeover is worth a warning.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class FencingOptions
{
    /// <summary>
    /// The canonical configuration section path for fencing options (<c>Headless:Fencing</c>).
    /// </summary>
    public const string SectionPath = "Headless:Fencing";

    // Keeps now + duration well inside every supported database timestamp range (year 9999 on SQL Server, SQLite,
    // and .NET DateTimeOffset readback from PostgreSQL).
    internal static readonly TimeSpan MaxAllowedLeaseDuration = TimeSpan.FromDays(36_500);

    /// <summary>
    /// Gets or sets the shortest duration a grant or renewal accepts. A lease shorter than a database round trip
    /// expires before its holder can use it. Must be at least 1 microsecond. Default: 1 second.
    /// </summary>
    public TimeSpan MinimumLeaseDuration { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets the longest duration a grant or renewal accepts. It bounds how long a crashed holder blocks the
    /// resource before a takeover or sweep can recover it. Must be at least <see cref="MinimumLeaseDuration" /> and at
    /// most 36,500 days. Default: 1 day.
    /// </summary>
    public TimeSpan MaximumLeaseDuration { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// Gets or sets the takeover count at which a takeover grant or a sweep's abandonment logs a warning, or
    /// <see langword="null" /> to log none. Every takeover at or above the threshold logs, so a lease that keeps
    /// failing keeps being reported until an attempt settles or releases it. Must be positive when set. Default:
    /// <see langword="null" />.
    /// </summary>
    /// <remarks>
    /// Off by default because what counts as too many depends on the work: a lease over flaky, restartable work may
    /// expect a few takeovers, while one over a short job should see none.
    /// </remarks>
    public int? TakeoverWarningThreshold { get; set; }

    /// <summary>
    /// Gets the bounded-batch draining limits for <see cref="IFencedLeases.PurgeAsync" /> and opt-in per-kind retention
    /// windows executed by the <c>fencing.leases</c> retention target.
    /// </summary>
    public FencingRetentionOptions Retention { get; } = new();
}

/// <summary>
/// Bounded-batch draining limits and opt-in per-kind retention windows for ended fenced lease rows.
/// </summary>
public sealed class FencingRetentionOptions
{
    /// <summary>
    /// Gets or sets the maximum number of ended lease rows deleted in a single database batch. Defaults to 500. Range:
    /// 1 to 4,000.
    /// </summary>
    public int BatchSize { get; set; } = RetentionBatchOptions.DefaultBatchSize;

    /// <summary>
    /// Gets or sets the maximum number of consecutive delete batches executed per purge pass. Defaults to 20. Range: 1
    /// to 1,000.
    /// </summary>
    public int MaxBatchesPerRun { get; set; } = RetentionBatchOptions.DefaultMaxBatchesPerRun;

    /// <summary>
    /// Gets or sets the soft monotonic time budget for one purge pass before yielding until the next scheduled pass.
    /// Defaults to 30 seconds. Range: greater than zero up to 10 minutes.
    /// </summary>
    public TimeSpan MaxRunDuration { get; set; } = RetentionBatchOptions.DefaultMaxRunDuration;

    /// <summary>
    /// Gets the opt-in map of lease <c>kind</c> to retention age for scheduled <c>fencing.leases</c> retention passes.
    /// Empty by default (disabled until at least one kind is configured).
    /// </summary>
    public Dictionary<string, TimeSpan> KindWindows { get; } = [with(StringComparer.Ordinal)];

    internal RetentionBatchOptions ToBatchOptions() =>
        new()
        {
            BatchSize = BatchSize,
            MaxBatchesPerRun = MaxBatchesPerRun,
            MaxRunDuration = MaxRunDuration,
        };
}

internal sealed class FencingOptionsValidator : AbstractValidator<FencingOptions>
{
    public FencingOptionsValidator()
    {
        RuleFor(x => x.MinimumLeaseDuration).GreaterThanOrEqualTo(SqlPortable.TimestampPrecision);
        RuleFor(x => x.MaximumLeaseDuration)
            .GreaterThanOrEqualTo(x => x.MinimumLeaseDuration)
            .LessThanOrEqualTo(FencingOptions.MaxAllowedLeaseDuration);
        RuleFor(x => x.TakeoverWarningThreshold).GreaterThan(0).When(x => x.TakeoverWarningThreshold.HasValue);
        RuleFor(x => x.Retention).NotNull().SetValidator(new FencingRetentionOptionsValidator());
    }
}

internal sealed class FencingRetentionOptionsValidator : AbstractValidator<FencingRetentionOptions>
{
    public FencingRetentionOptionsValidator()
    {
        RuleFor(x => x.BatchSize).InclusiveBetween(1, RetentionBatchOptions.MaxBatchSize);
        RuleFor(x => x.MaxBatchesPerRun).InclusiveBetween(1, RetentionBatchOptions.MaxBatchesPerRunLimit);
        RuleFor(x => x.MaxRunDuration)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRunDurationLimit);
        RuleForEach(x => x.KindWindows)
            .Must(static kvp =>
                LeaseRequestResolver.IsValidKind(kvp.Key)
                && kvp.Value >= TimeSpan.Zero
                && kvp.Value <= RetentionBatchOptions.MaxRetentionWindow
            )
            .WithMessage(
                "Each Retention.KindWindows entry must specify a valid portable lease kind and a non-negative window up to 36,500 days."
            );
    }
}
