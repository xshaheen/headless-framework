// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Blobs;
using Headless.ConfigurationSchema;
using Headless.Hosting;

namespace Headless.Tabular;

/// <summary>Host-wide options for the stateful Headless tabular import pipeline and multi-part blob exports.</summary>
[ConfigurationSchema(SectionPath)]
public sealed class TabularImportsOptions
{
    /// <summary>
    /// The canonical configuration section path for tabular import options (<c>Headless:Tabular:Imports</c>).
    /// </summary>
    public const string SectionPath = "Headless:Tabular:Imports";

    /// <summary>Blob container where staged import uploads are stored. Default: <c>"tabular-imports"</c>.</summary>
    public string StagingContainer { get; set; } = "tabular-imports";

    /// <summary>Key prefix applied inside <see cref="StagingContainer" /> for staged blobs. Default: <c>"staged"</c>.</summary>
    public string StagingPrefix { get; set; } = "staged";

    /// <summary>Default lifetime of a staged or previewed import before the sweep expires it. Default: 24 hours.</summary>
    public TimeSpan DefaultPreviewTtl { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Maximum allowed preview TTL a caller may request (at most 3,650 days). Default: 7 days.</summary>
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
    /// Optional background sweep cadence for the in-process hosted service (at most <c>uint.MaxValue - 1</c> ms, about
    /// 49.7 days). Set to <see langword="null" /> when a recurring Jobs schedule or external caller drives
    /// <see cref="ITabularImportSweeper" />. Default: 15 minutes.
    /// </summary>
    public TimeSpan? SweepInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Maximum number of expired runs processed per sweep call. Default: 100.</summary>
    public int SweepBatchSize { get; set; } = 100;

    /// <summary>Optional named <c>IBlobStorage</c> store key. When <see langword="null" />, uses the default <c>IBlobStorage</c>.</summary>
    public string? BlobStoreName { get; set; }

    /// <summary>
    /// Whether to delete the staged blob automatically after a confirmed import completes. When enabled,
    /// <see cref="ITabularImportSweeper" /> also deletes staged blobs of completed runs whose blobs have not yet been
    /// deleted, including imports that completed before this option was turned on. Default: <see langword="false" />.
    /// </summary>
    public bool DeleteStagedBlobOnComplete { get; set; }

    /// <summary>
    /// Optional timeout after which an unleased <see cref="TabularImportStatus.Confirming" /> run with no progress
    /// (never leased, released without resuming, or whose lease expired more than this duration ago) is transitioned
    /// to <see cref="TabularImportStatus.Expired" /> by <see cref="ITabularImportSweeper" /> so its staged blob can be
    /// deleted and retention can later purge the run. <see langword="null" /> disables stalled-confirm sweeping
    /// (default). Must be positive and at most 3,650 days when set.
    /// </summary>
    public TimeSpan? StalledConfirmTimeout { get; set; }

    /// <summary>
    /// Opt-in row-level retention policy for terminal import runs (<see cref="TabularImportStatus.Completed" />,
    /// <see cref="TabularImportStatus.Failed" />, <see cref="TabularImportStatus.Expired" />, and
    /// <see cref="TabularImportStatus.Cancelled" />) and their child row results. Defaults to
    /// <see cref="RetentionPolicyOptions.Window" /> = <see langword="null" /> (disabled; rows are kept indefinitely).
    /// Once terminal runs are purged, their <c>ContentSha256</c> history is no longer retained for duplicate detection.
    /// </summary>
    public RetentionPolicyOptions Retention { get; } = new();
}

internal sealed class TabularImportsOptionsValidator : AbstractValidator<TabularImportsOptions>
{
    // Adding an unbounded TTL to the current time overflows DateTimeOffset and SQL date arithmetic at StageAsync.
    private static readonly TimeSpan _MaxPreviewTtl = TimeSpan.FromDays(3650);

    // The longest delay Task.Delay accepts. A longer interval would throw on the first sweep wait.
    private static readonly TimeSpan _MaxSweepInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    public TabularImportsOptionsValidator()
    {
        RuleFor(x => x.StagingContainer)
            .NotEmpty()
            .MaximumLength(TabularImportFieldLimits.BlobContainerMaxLength)
            .Must(static v => v.Trim().Length == v.Length)
            .WithMessage("StagingContainer must not have leading or trailing whitespace.");

        RuleFor(x => x.StagingPrefix)
            .MaximumLength(128)
            .Must(static v => v is null || v.Trim().Length == v.Length)
            .WithMessage("StagingPrefix must not have leading or trailing whitespace.")
            .Must(_IsValidStagingPrefix)
            .WithMessage(
                "StagingPrefix must be empty or a valid relative blob path without path traversal, control characters, or unpaired surrogates."
            );

        RuleFor(x => x.DefaultPreviewTtl).GreaterThan(TimeSpan.Zero);
        RuleFor(x => x.MaxPreviewTtl).GreaterThanOrEqualTo(x => x.DefaultPreviewTtl).LessThanOrEqualTo(_MaxPreviewTtl);
        RuleFor(x => x.ChunkSize).InclusiveBetween(1, 50_000);
        RuleFor(x => x.DefaultMaxPreviewErrors).InclusiveBetween(1, 100_000);
        RuleFor(x => x.ConfirmLeaseDuration).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(24));
        RuleFor(x => x.DefaultConfirmMode).IsInEnum();
        RuleFor(x => x.SweepInterval)
            .Must(static interval =>
                interval is null || (interval.Value > TimeSpan.Zero && interval.Value <= _MaxSweepInterval)
            )
            .WithMessage(
                "SweepInterval must be positive and must not exceed the maximum .NET timer interval when set."
            );
        RuleFor(x => x.SweepBatchSize).InclusiveBetween(1, 5_000);
        RuleFor(x => x.StalledConfirmTimeout)
            .Must(static timeout =>
                timeout is null || (timeout.Value > TimeSpan.Zero && timeout.Value <= _MaxPreviewTtl)
            )
            .WithMessage("StalledConfirmTimeout must be positive and must not exceed 3,650 days when set.");
        RuleFor(x => x.Retention).NotNull().SetValidator(new RetentionPolicyOptionsValidator());
    }

    private static bool _IsValidStagingPrefix(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        var trimmed = value.Trim('/');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c < 32)
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= trimmed.Length || !char.IsLowSurrogate(trimmed[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return false;
            }
        }

        try
        {
            PathValidation.ValidatePathSegment(trimmed);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
