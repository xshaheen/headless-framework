// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

#pragma warning disable MA0048 // Companion options and validators live together by repository convention.

/// <summary>
/// Opt-in retention configuration for purging old audit log entries through the framework retention runner.
/// </summary>
/// <remarks>
/// <para>
/// Configure via <see cref="HeadlessAuditLogSetupBuilder.ConfigureRetention()"/> or its overloads inside
/// <c>AddHeadlessAuditLog(setup =&gt; …)</c>. Leaving <see cref="Window"/> <see langword="null"/> keeps scheduled
/// audit-log retention disabled so compliance data is never purged unless explicitly opted in.
/// </para>
/// <para>
/// On a PostgreSQL table partitioned by month, retention drops whole months instead of deleting rows, so
/// <see cref="BatchSize"/>, <see cref="MaxBatchesPerRun"/>, and <see cref="MaxRunDuration"/> do not apply. The months
/// ahead are created whatever <see cref="Window"/> is.
/// </para>
/// </remarks>
[ConfigurationSchema(SectionPath)]
public sealed class AuditLogRetentionOptions
{
    /// <summary>The canonical configuration section path for audit log retention options (<c>Headless:AuditLog:Retention</c>).</summary>
    public const string SectionPath = "Headless:AuditLog:Retention";

    /// <summary>
    /// Gets or sets how long audit log entries are retained before scheduled retention purges them. Defaults to
    /// <see langword="null"/> (opt-in disabled; nothing is deleted until configured). When both this value and
    /// <see cref="AuditLogStorageOptions.MinimumRetention"/> are configured, this value must be greater than or equal
    /// to <see cref="AuditLogStorageOptions.MinimumRetention"/>. On a partitioned table a month is dropped once all of
    /// it is older than this value, so an entry may outlive it by up to a month.
    /// </summary>
    public TimeSpan? Window { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of audit log entries deleted in a single database batch. Defaults to 500.
    /// Range: 1 to 4,000.
    /// </summary>
    public int BatchSize { get; set; } = RetentionBatchOptions.DefaultBatchSize;

    /// <summary>
    /// Gets or sets the maximum number of consecutive batches executed in one retention pass. Defaults to 20.
    /// Range: 1 to 1,000.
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

internal sealed class AuditLogRetentionOptionsValidator : AbstractValidator<AuditLogRetentionOptions>
{
    public AuditLogRetentionOptionsValidator(IOptions<AuditLogStorageOptions>? storageOptions = null)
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
        RuleFor(x => x.Window)
            .Must(window =>
                storageOptions?.Value.MinimumRetention is not { } minimumRetention || window!.Value >= minimumRetention
            )
            .When(x => x.Window is not null)
            .WithMessage(_ =>
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"AuditLog retention Window must be greater than or equal to {nameof(AuditLogStorageOptions)}.{nameof(AuditLogStorageOptions.MinimumRetention)} ({storageOptions?.Value.MinimumRetention})."
                )
            );
    }
}
