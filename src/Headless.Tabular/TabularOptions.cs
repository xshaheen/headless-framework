// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Tabular;

/// <summary>Host-wide options for Headless tabular format guards, exports, and the import pipeline.</summary>
[PublicAPI]
public sealed class TabularOptions
{
    /// <summary>Default per-open limits enforced on CSV and <c>.xlsx</c> reads.</summary>
    public TabularLimitsOptions Limits { get; set; } = new();

    /// <summary>Blob container where staged import uploads are stored. Default: <c>"tabular-imports"</c>.</summary>
    public string StagingContainer { get; set; } = "tabular-imports";

    /// <summary>Key prefix applied inside <see cref="StagingContainer" /> for staged blobs. Default: <c>"staged"</c>.</summary>
    public string StagingPrefix { get; set; } = "staged";

    /// <summary>Default lifetime of a staged or previewed import before the sweep expires it. Default: 24 hours.</summary>
    public TimeSpan DefaultPreviewTtl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Maximum allowed preview TTL a caller may request. Default: 7 days.</summary>
    public TimeSpan MaxPreviewTtl { get; set; } = TimeSpan.FromDays(7);

    /// <summary>Number of rows classified and committed per chunk during preview and confirm. Default: 500.</summary>
    public int ChunkSize { get; set; } = 500;

    /// <summary>Maximum row-level errors returned by default from a preview pass. Default: 1,000.</summary>
    public int DefaultMaxPreviewErrors { get; set; } = 1_000;

    /// <summary>Duration of the fenced worker lease held while executing a confirmed import. Default: 5 minutes.</summary>
    public TimeSpan ConfirmLeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Default confirmation execution mode when a request omits <see cref="TabularImportConfirmRequest.Mode" />. Default: <see cref="TabularConfirmMode.Inline" />.</summary>
    public TabularConfirmMode DefaultConfirmMode { get; set; } = TabularConfirmMode.Inline;

    /// <summary>
    /// Optional background sweep cadence for the in-process hosted service. Set to <see langword="null" /> when a
    /// recurring Jobs schedule or external caller drives <see cref="ITabularImportSweeper" />. Default: 15 minutes.
    /// </summary>
    public TimeSpan? SweepInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Maximum number of expired runs processed per sweep call. Default: 100.</summary>
    public int SweepBatchSize { get; set; } = 100;

    /// <summary>Optional named <c>IBlobStorage</c> store key. When <see langword="null" />, uses the default <c>IBlobStorage</c>.</summary>
    public string? BlobStoreName { get; set; }

    /// <summary>Whether to delete the staged blob automatically after a confirmed import finishes cleanly. Default: <see langword="false" />.</summary>
    public bool DeleteStagedBlobOnComplete { get; set; }
}

internal sealed class TabularOptionsValidator : AbstractValidator<TabularOptions>
{
    public TabularOptionsValidator()
    {
        RuleFor(x => x.Limits).NotNull();
        When(
            x => x.Limits is not null,
            () =>
            {
                RuleFor(x => x.Limits.MaxBytes).GreaterThan(0);
                RuleFor(x => x.Limits.MaxRows).GreaterThan(0);
                RuleFor(x => x.Limits.MaxColumns).GreaterThan(0).LessThanOrEqualTo(16_384);
                RuleFor(x => x.Limits.MaxRecordLength).GreaterThan(0);
                RuleFor(x => x.Limits.Zip).NotNull();
                When(
                    x => x.Limits.Zip is not null,
                    () =>
                    {
                        RuleFor(x => x.Limits.Zip.MaxEntries).GreaterThan(0);
                        RuleFor(x => x.Limits.Zip.MaxUncompressedBytes).GreaterThan(0);
                        RuleFor(x => x.Limits.Zip.MaxCompressionRatio).GreaterThan(1.0);
                        RuleFor(x => x.Limits.Zip.RatioThresholdBytes).GreaterThanOrEqualTo(0);
                    }
                );
            }
        );

        RuleFor(x => x.StagingContainer)
            .NotEmpty()
            .MaximumLength(TabularImportFieldLimits.BlobContainerMaxLength)
            .Must(static v => v.Trim().Length == v.Length)
            .WithMessage("StagingContainer must not have leading or trailing whitespace.");

        RuleFor(x => x.StagingPrefix)
            .MaximumLength(128)
            .Must(static v => v is null || v.Trim().Length == v.Length)
            .WithMessage("StagingPrefix must not have leading or trailing whitespace.");

        RuleFor(x => x.DefaultPreviewTtl).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.MaxPreviewTtl).GreaterThanOrEqualTo(x => x.DefaultPreviewTtl);
        RuleFor(x => x.ChunkSize).InclusiveBetween(1, 50_000);
        RuleFor(x => x.DefaultMaxPreviewErrors).InclusiveBetween(1, 100_000);
        RuleFor(x => x.ConfirmLeaseDuration).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(24));
        RuleFor(x => x.DefaultConfirmMode).IsInEnum();
        RuleFor(x => x.SweepInterval)
            .Must(static interval => interval is null || interval.Value > TimeSpan.Zero)
            .WithMessage("SweepInterval must be positive when set.");
        RuleFor(x => x.SweepBatchSize).InclusiveBetween(1, 5_000);
    }
}
