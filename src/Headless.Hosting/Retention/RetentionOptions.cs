// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Hosting;

#pragma warning disable MA0048 // Companion options and validators live together by repository convention.

/// <summary>
/// Shared bounded-batching controls for operational retention passes on stores that own their own retention window
/// property.
/// </summary>
[PublicAPI]
public sealed class RetentionBatchOptions
{
    /// <summary>Default maximum rows deleted per database batch (500).</summary>
    public const int DefaultBatchSize = 500;

    /// <summary>
    /// Upper bound for <see cref="BatchSize"/> (4,000), staying safely below SQL Server's ~5,000-row lock escalation
    /// threshold.
    /// </summary>
    public const int MaxBatchSize = 4_000;

    /// <summary>Default maximum batches executed per retention run (20).</summary>
    public const int DefaultMaxBatchesPerRun = 20;

    /// <summary>Upper bound for <see cref="MaxBatchesPerRun"/> (1,000).</summary>
    public const int MaxBatchesPerRunLimit = 1_000;

    /// <summary>Default maximum monotonic duration allowed per retention run (30 seconds).</summary>
    public static readonly TimeSpan DefaultMaxRunDuration = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound for <see cref="MaxRunDuration"/> (10 minutes).</summary>
    public static readonly TimeSpan MaxRunDurationLimit = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Upper bound for any configured retention window (36,500 days / ~100 years), preventing SQL date-math overflow.
    /// </summary>
    public static readonly TimeSpan MaxRetentionWindow = TimeSpan.FromDays(36_500);

    /// <summary>
    /// Gets or sets the maximum number of rows deleted in a single database batch. Defaults to 500. Range: 1 to 4,000.
    /// </summary>
    public int BatchSize { get; set; } = DefaultBatchSize;

    /// <summary>
    /// Gets or sets the maximum number of consecutive batches executed in one retention pass. Defaults to 20. Range: 1
    /// to 1,000.
    /// </summary>
    public int MaxBatchesPerRun { get; set; } = DefaultMaxBatchesPerRun;

    /// <summary>
    /// Gets or sets the soft monotonic time budget for one retention pass before yielding until the next scheduled
    /// pass. Defaults to 30 seconds. Range: greater than zero up to 10 minutes.
    /// </summary>
    public TimeSpan MaxRunDuration { get; set; } = DefaultMaxRunDuration;
}

/// <summary>
/// Shared opt-in retention policy options combining a nullable retention <see cref="Window"/> with bounded-batch
/// draining limits.
/// </summary>
[PublicAPI]
public sealed class RetentionPolicyOptions
{
    /// <summary>
    /// Gets or sets how long terminal records are retained before deletion. Defaults to <see langword="null"/>
    /// (opt-in disabled; nothing is deleted until configured).
    /// </summary>
    public TimeSpan? Window { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of rows deleted in a single database batch. Defaults to 500. Range: 1 to 4,000.
    /// </summary>
    public int BatchSize { get; set; } = RetentionBatchOptions.DefaultBatchSize;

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

    /// <summary>Projects the batching bounds onto a <see cref="RetentionBatchOptions"/> snapshot.</summary>
    internal RetentionBatchOptions ToBatchOptions() =>
        new()
        {
            BatchSize = BatchSize,
            MaxBatchesPerRun = MaxBatchesPerRun,
            MaxRunDuration = MaxRunDuration,
        };
}

/// <summary>Validates <see cref="RetentionBatchOptions"/>.</summary>
[PublicAPI]
public sealed class RetentionBatchOptionsValidator : AbstractValidator<RetentionBatchOptions>
{
    /// <summary>Initializes a new instance of the <see cref="RetentionBatchOptionsValidator"/> class.</summary>
    public RetentionBatchOptionsValidator()
    {
        RuleFor(x => x.BatchSize).InclusiveBetween(1, RetentionBatchOptions.MaxBatchSize);
        RuleFor(x => x.MaxBatchesPerRun).InclusiveBetween(1, RetentionBatchOptions.MaxBatchesPerRunLimit);
        RuleFor(x => x.MaxRunDuration)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRunDurationLimit);
    }
}

/// <summary>Validates <see cref="RetentionPolicyOptions"/>.</summary>
[PublicAPI]
public sealed class RetentionPolicyOptionsValidator : AbstractValidator<RetentionPolicyOptions>
{
    /// <summary>Initializes a new instance of the <see cref="RetentionPolicyOptionsValidator"/> class.</summary>
    public RetentionPolicyOptionsValidator()
    {
        RuleFor(x => x.Window)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRetentionWindow)
            .When(x => x.Window is not null);
        RuleFor(x => x.BatchSize).InclusiveBetween(1, RetentionBatchOptions.MaxBatchSize);
        RuleFor(x => x.MaxBatchesPerRun).InclusiveBetween(1, RetentionBatchOptions.MaxBatchesPerRunLimit);
        RuleFor(x => x.MaxRunDuration)
            .GreaterThan(TimeSpan.Zero)
            .LessThanOrEqualTo(RetentionBatchOptions.MaxRunDurationLimit);
    }
}
