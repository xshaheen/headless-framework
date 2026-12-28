// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Hosting;
using Headless.Sql;

namespace Headless.Idempotency;

#pragma warning disable MA0048 // Companion options and validators live together by repository convention.

/// <summary>Defaults for admissions and the schedule of the retention purge.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class IdempotentOperationsOptions
{
    /// <summary>
    /// The canonical configuration section path for idempotency options (<c>Headless:Idempotency</c>).
    /// </summary>
    public const string SectionPath = "Headless:Idempotency";

    /// <summary>
    /// Gets or sets how long a record replays after completion when the caller does not pass a retention. Default:
    /// 24 hours.
    /// </summary>
    public TimeSpan DefaultRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets or sets how long an admitted attempt owns its key, unless renewed, when the caller does not pass a lease
    /// duration. A crashed attempt blocks its key this long before the next admission can take it over. Must fall
    /// within <see cref="MinimumLeaseDuration" /> and <see cref="MaximumLeaseDuration" />. Default: 2 minutes.
    /// </summary>
    public TimeSpan DefaultLeaseDuration { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets or sets the shortest lease duration an admission or renewal accepts. Default: 1 second.
    /// </summary>
    public TimeSpan MinimumLeaseDuration { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets or sets the longest lease duration an admission or renewal accepts. It bounds how long a crashed attempt
    /// blocks its key. Default: 1 day.
    /// </summary>
    public TimeSpan MaximumLeaseDuration { get; set; } = TimeSpan.FromDays(1);

    /// <summary>
    /// The longest supported <see cref="PurgeInterval" /> (<c>uint.MaxValue - 1</c> ms, ~49.71 days), matching the
    /// .NET <see cref="TimeProvider" /> timer ceiling.
    /// </summary>
    internal static readonly TimeSpan MaxPurgeInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    /// <summary>
    /// Gets or sets how often the built-in retention background service deletes records past their retention whose
    /// lease is no longer live. <see langword="null" /> disables the background service, for hosts that keep records
    /// forever or delegate scheduled purging to <see cref="UseRetentionRunner" /> / external <c>retention run</c>.
    /// Default: 1 hour.
    /// </summary>
    public TimeSpan? PurgeInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets or sets whether scheduled <see cref="IRetentionRunner.RunAllAsync" /> passes (such as the
    /// <c>headless.retention</c> cron job or bare <c>retention run</c>) own idempotency retention instead of the
    /// built-in <see cref="PurgeInterval" /> background loop. When <see langword="true" />, the background loop stays
    /// idle and the <c>idempotency.records</c> retention target is enabled (for stores that delete records). When
    /// <see langword="false" /> (default), setting <see cref="PurgeInterval" /> to <see langword="null" /> disables
    /// scheduled purging completely so records are kept until manually purged via
    /// <c>retention run --target idempotency.records</c>.
    /// </summary>
    public bool UseRetentionRunner { get; set; }

    /// <summary>
    /// Gets or sets the most records one purge statement deletes, which bounds how long it holds locks. Backed by
    /// <see cref="Retention" /><c>.BatchSize</c>. Default: 1,000. Range: 1 to 4,000.
    /// </summary>
    public int PurgeBatchSize
    {
        get => Retention.BatchSize;
        set => Retention.BatchSize = value;
    }

    /// <summary>
    /// Gets the bounded-batch draining limits for background and on-demand idempotency retention passes.
    /// <see cref="IdempotencyRetentionOptions.BatchSize" /> defaults to 1,000 and stays synchronized with
    /// <see cref="PurgeBatchSize" />.
    /// </summary>
    public IdempotencyRetentionOptions Retention { get; } = new();
}

/// <summary>Bounded-batch draining limits for idempotency record retention passes.</summary>
public sealed class IdempotencyRetentionOptions
{
    /// <summary>Default maximum idempotency records deleted in a single database batch (1,000).</summary>
    public const int DefaultBatchSize = 1_000;

    /// <summary>
    /// Gets or sets the maximum number of idempotency records deleted in a single database batch. Defaults to 1,000.
    /// Range: 1 to 4,000.
    /// </summary>
    public int BatchSize { get; set; } = DefaultBatchSize;

    /// <summary>
    /// Gets or sets the maximum number of consecutive batches executed in one retention pass. Defaults to 20. Range: 1
    /// to 1,000.
    /// </summary>
    public int MaxBatchesPerRun { get; set; } = RetentionBatchOptions.DefaultMaxBatchesPerRun;

    /// <summary>
    /// Gets or sets the soft monotonic time budget for one retention pass before yielding until the next scheduled
    /// pass. Defaults to 30 seconds. Range: greater than zero up to 10 minutes.
    /// </summary>
    public TimeSpan MaxRunDuration { get; set; } = RetentionBatchOptions.DefaultMaxRunDuration;

    internal RetentionBatchOptions ToBatchOptions() =>
        new()
        {
            BatchSize = BatchSize,
            MaxBatchesPerRun = MaxBatchesPerRun,
            MaxRunDuration = MaxRunDuration,
        };
}

internal sealed class IdempotentOperationsOptionsValidator : AbstractValidator<IdempotentOperationsOptions>
{
    public IdempotentOperationsOptionsValidator()
    {
        RuleFor(x => x.DefaultRetention)
            .GreaterThanOrEqualTo(SqlPortable.TimestampPrecision)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRetentionWindow);
        RuleFor(x => x.MinimumLeaseDuration).GreaterThanOrEqualTo(SqlPortable.TimestampPrecision);
        RuleFor(x => x.MaximumLeaseDuration)
            .GreaterThanOrEqualTo(x => x.MinimumLeaseDuration)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRetentionWindow);
        RuleFor(x => x.DefaultLeaseDuration)
            .GreaterThanOrEqualTo(x => x.MinimumLeaseDuration)
            .LessThanOrEqualTo(x => x.MaximumLeaseDuration);
        RuleFor(x => x.PurgeInterval)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(IdempotentOperationsOptions.MaxPurgeInterval)
            .When(x => x.PurgeInterval is not null);
        RuleFor(x => x.PurgeBatchSize).InclusiveBetween(1, RetentionBatchOptions.MaxBatchSize);
        RuleFor(x => x.Retention).NotNull().SetValidator(new IdempotencyRetentionOptionsValidator());
    }
}

internal sealed class IdempotencyRetentionOptionsValidator : AbstractValidator<IdempotencyRetentionOptions>
{
    public IdempotencyRetentionOptionsValidator()
    {
        RuleFor(x => x.BatchSize).InclusiveBetween(1, RetentionBatchOptions.MaxBatchSize);
        RuleFor(x => x.MaxBatchesPerRun).InclusiveBetween(1, RetentionBatchOptions.MaxBatchesPerRunLimit);
        RuleFor(x => x.MaxRunDuration)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRunDurationLimit);
    }
}
