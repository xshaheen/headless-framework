// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Blobs;

namespace Headless.Tabular;

/// <summary>Snapshot of a persisted tabular import run.</summary>
public sealed record TabularImportRun
{
    public required string ImportId { get; init; }

    public required string TenantId { get; init; }

    public required string ImportType { get; init; }

    public required TabularFormat Format { get; init; }

    public required BlobLocation StagedBlob { get; init; }

    public required string FileName { get; init; }

    public required string ContentSha256 { get; init; }

    public required long ByteLength { get; init; }

    public string? OwnerId { get; init; }

    /// <summary>Optional identifier of the actor who confirmed the import, when supplied on confirm.</summary>
    public string? ConfirmedBy { get; init; }

    /// <summary>Optional opaque key-value metadata persisted when the run was confirmed.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    public required string CultureName { get; init; }

    public required TabularImportStatus Status { get; init; }

    public TabularConfirmMode? ConfirmMode { get; init; }

    public required TabularImportProgress Progress { get; init; }

    public string? FailureCode { get; init; }

    public string? FailureMessage { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public DateTimeOffset? PreviewedAt { get; init; }

    public DateTimeOffset? ConfirmedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public bool BlobDeleted { get; init; }
}

/// <summary>Outcome progress counts recorded for an import run during preview and chunked confirmation.</summary>
public sealed record TabularImportProgress
{
    /// <summary>Total data rows scanned during preview.</summary>
    public int TotalRows { get; init; }

    /// <summary>1-based file or worksheet row number of the last durably committed row (0 when no chunk has committed yet).</summary>
    public int LastCommittedRow { get; init; }

    /// <summary>Rows classified as <see cref="TabularRowOutcome.New" /> during preview.</summary>
    public int PreviewNewCount { get; init; }

    /// <summary>Rows classified as <see cref="TabularRowOutcome.Update" /> during preview.</summary>
    public int PreviewUpdateCount { get; init; }

    /// <summary>Rows classified as <see cref="TabularRowOutcome.Skip" /> during preview.</summary>
    public int PreviewSkipCount { get; init; }

    /// <summary>Rows classified as <see cref="TabularRowOutcome.Invalid" /> during preview.</summary>
    public int PreviewInvalidCount { get; init; }

    /// <summary>Total row-level errors reported during preview.</summary>
    public int PreviewErrorCount { get; init; }

    /// <summary>Rows committed as <see cref="TabularRowOutcome.New" /> during confirmation.</summary>
    public int CommittedNewCount { get; init; }

    /// <summary>Rows committed as <see cref="TabularRowOutcome.Update" /> during confirmation.</summary>
    public int CommittedUpdateCount { get; init; }

    /// <summary>Rows committed as <see cref="TabularRowOutcome.Skip" /> during confirmation.</summary>
    public int CommittedSkipCount { get; init; }

    /// <summary>Rows skipped as <see cref="TabularRowOutcome.Invalid" /> during confirmation.</summary>
    public int CommittedInvalidCount { get; init; }

    /// <summary>Total rows processed across all committed chunks.</summary>
    public int CommittedTotalCount =>
        CommittedNewCount + CommittedUpdateCount + CommittedSkipCount + CommittedInvalidCount;
}

/// <summary>Request to stage a raw uploaded tabular stream into blob storage and record a new import run.</summary>
public sealed record TabularImportStageRequest
{
    /// <summary>Registered import handler name (<see cref="ITabularImportHandler.ImportType" />).</summary>
    public required string ImportType { get; init; }

    /// <summary>Format of the uploaded file.</summary>
    public required TabularFormat Format { get; init; }

    /// <summary>Original uploaded file name (for audit/display).</summary>
    public required string FileName { get; init; }

    /// <summary>Readable stream containing the uploaded file bytes.</summary>
    public required Stream Content { get; init; }

    /// <summary>Explicit parse culture stored with the run so preview and confirm parse identically. Default: <see cref="CultureInfo.InvariantCulture" />.</summary>
    public CultureInfo Culture { get; init; } = CultureInfo.InvariantCulture;

    /// <summary>Optional owner identifier (for example, the user ID who initiated the upload).</summary>
    public string? OwnerId { get; init; }

    /// <summary>Optional identifier of the actor who confirmed the import, when supplied on confirm.</summary>
    public string? ConfirmedBy { get; init; }

    /// <summary>Optional opaque key-value metadata persisted when the run was confirmed.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }

    /// <summary>Optional explicit import identifier; generated as a Version 7 GUID when omitted.</summary>
    public string? ImportId { get; init; }

    /// <summary>Optional explicit code page for legacy CSV encodings (never guessed).</summary>
    public int? CodePage { get; init; }

    /// <summary>Optional explicit single-character CSV delimiter override (cannot be <c>\r</c>, <c>\n</c>, or <c>"</c>).</summary>
    public string? Delimiter { get; init; }

    /// <summary>
    /// Quoting policy applied when reading CSV files. Ignored for <c>.xlsx</c>. Default:
    /// <see cref="TabularQuoteMode.Strict" />.
    /// </summary>
    public TabularQuoteMode QuoteMode { get; init; } = TabularQuoteMode.Strict;

    /// <summary>Optional <c>.xlsx</c> worksheet name.</summary>
    public string? SheetName { get; init; }

    /// <summary>Zero-based <c>.xlsx</c> worksheet index when <see cref="SheetName" /> is <see langword="null" />.</summary>
    public int SheetIndex { get; init; }

    /// <summary>Whether the first non-directive row contains headers. Default: <see langword="true" />.</summary>
    public bool HasHeaderRow { get; init; } = true;

    /// <summary>Whether to trim leading and trailing whitespace on read. Default: <see langword="false" />.</summary>
    public bool TrimWhitespace { get; init; }

    /// <summary>Optional preview expiry TTL override. When <see langword="null" />, the configured default applies.</summary>
    public TimeSpan? PreviewTtl { get; init; }
}

/// <summary>Optional overrides for a validate-only preview pass.</summary>
public sealed record TabularImportPreviewRequest
{
    /// <summary>Maximum number of row-level errors returned in <see cref="TabularImportPreview.Errors" />. When <see langword="null" />, the configured default applies.</summary>
    public int? MaxErrors { get; init; }

    /// <summary>Maximum number of classified sample rows returned in <see cref="TabularImportPreview.SampleRows" />. Default: 50.</summary>
    public int MaxSampleRows { get; init; } = 50;

    /// <summary>
    /// Whether the preview returns text from the file: <see cref="TabularRowError.RawValue" /> and
    /// <see cref="TabularImportPreviewRow.Key" />. Both may hold personal data, so turn it on only for a caller allowed
    /// to read the file. Default: <see langword="false" />.
    /// </summary>
    public bool IncludeCellValues { get; init; }
}

/// <summary>A single classified row returned in a validate-only import preview.</summary>
public sealed record TabularImportPreviewRow
{
    public required int RowNumber { get; init; }

    /// <summary>
    /// The row's match key, or <see langword="null" /> for an invalid row and when
    /// <see cref="TabularImportPreviewRequest.IncludeCellValues" /> is off.
    /// </summary>
    public string? Key { get; init; }

    public required TabularRowOutcome Outcome { get; init; }

    public IReadOnlyList<TabularRowError> Errors { get; init; } = [];
}

/// <summary>Result of a validate-only preview pass over a staged tabular upload.</summary>
public sealed record TabularImportPreview
{
    public required TabularImportRun Run { get; init; }

    public required IReadOnlyList<string> Headers { get; init; }

    public required IReadOnlyList<TabularImportPreviewRow> SampleRows { get; init; }

    public required IReadOnlyList<TabularRowError> Errors { get; init; }

    public required bool ErrorsTruncated { get; init; }
}

/// <summary>Request to confirm a previewed import run.</summary>
public sealed record TabularImportConfirmRequest
{
    /// <summary>Expected SHA-256 hex digest of the staged file. Confirmation fails with <c>g:tabular_import_hash_mismatch</c> if it does not match.</summary>
    public required string ExpectedContentSha256 { get; init; }

    /// <summary>Execution mode. When <see langword="null" />, uses the configured default mode.</summary>
    public TabularConfirmMode? Mode { get; init; }

    /// <summary>Whether confirmation is permitted when preview recorded invalid rows (invalid rows are skipped during commit). Default: <see langword="false" />.</summary>
    public bool AllowInvalidRows { get; init; }

    /// <summary>Optional identifier of the actor confirming the import (for example, a user ID distinct from <see cref="TabularImportRun.OwnerId" />).</summary>
    public string? ConfirmedBy { get; init; }

    /// <summary>
    /// Optional opaque key-value metadata persisted with the run on confirmation (for example, PII-free actor or
    /// correlation IDs consumed by <see cref="ITabularImportExecutionHook" />). Never store personal data here.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>Result of confirming an import run.</summary>
public sealed record TabularImportConfirmResult
{
    public required TabularImportRun Run { get; init; }

    /// <summary><see langword="true" /> when this call transitioned the run to confirming; <see langword="false" /> when an identical confirm was already accepted or completed.</summary>
    public required bool NewlyConfirmed { get; init; }

    /// <summary>Dispatched background job ID when confirmed or re-dispatched with <see cref="TabularConfirmMode.Job" />; <see langword="null" /> when the run was already completed.</summary>
    public Guid? JobId { get; init; }

    /// <summary>Dispatched messaging receipt message ID when confirmed or re-dispatched with <see cref="TabularConfirmMode.Outbox" />; <see langword="null" /> when the run was already completed.</summary>
    public string? MessageId { get; init; }
}

/// <summary>Durable checkpoint token committed atomically with a chunk's business writes.</summary>
public sealed record TabularImportCheckpoint
{
    public required string TenantId { get; init; }

    public required string ImportId { get; init; }

    public required long LeaseGeneration { get; init; }

    public required int LastCommittedRow { get; init; }

    public required int DeltaNewCount { get; init; }

    public required int DeltaUpdateCount { get; init; }

    public required int DeltaSkipCount { get; init; }

    public required int DeltaInvalidCount { get; init; }

    /// <summary>
    /// The chunk's rows that wrote nothing (<see cref="TabularRowOutcome.Skip" /> or
    /// <see cref="TabularRowOutcome.Invalid" />), stored in the same transaction as the counts.
    /// </summary>
    public IReadOnlyList<TabularImportRowResult> RowResults { get; init; } = [];

    /// <summary>Marks the chunk this checkpoint came from as recorded, however the handler recorded it.</summary>
    internal Action? Recorded { get; init; }
}

/// <summary>
/// One stored issue or outcome for a row that a previewed or confirmed import skipped or refused. A single row may
/// have multiple entries ordered by <see cref="IssueIndex" />. It never holds a value from the file.
/// </summary>
public sealed record TabularImportRowResult
{
    /// <summary>1-based row number, as in <see cref="TabularRow.RowNumber" />.</summary>
    public required int RowNumber { get; init; }

    /// <summary>Zero-based ordinal distinguishing multiple issues recorded for the same <see cref="RowNumber" />.</summary>
    public int IssueIndex { get; init; }

    /// <summary><see cref="TabularRowOutcome.Skip" /> or <see cref="TabularRowOutcome.Invalid" />.</summary>
    public required TabularRowOutcome Outcome { get; init; }

    /// <summary>
    /// Column header or logical field name associated with this issue, or <see langword="null" /> for a whole-row
    /// outcome or when no column applies.
    /// </summary>
    public string? Column { get; init; }

    /// <summary>
    /// The reason code: the one passed to <see cref="TabularImportChunk{TRow}.Report(int, TabularRowOutcome, string?, string?)" />,
    /// or the error code of a row that failed parsing or validation. <see langword="null" /> when classification alone
    /// decided the outcome.
    /// </summary>
    public string? Code { get; init; }
}

/// <summary>Summary returned by <see cref="ITabularImportSweeper.SweepExpiredAsync" />.</summary>
public sealed record TabularImportSweepResult
{
    /// <summary>
    /// Number of expired staged/previewed runs (and stalled unleased confirming runs when
    /// <c>TabularImportsOptions.StalledConfirmTimeout</c> is enabled) marked <see cref="TabularImportStatus.Expired" />
    /// (completed runs are never counted here).
    /// </summary>
    public required int ExpiredRuns { get; init; }

    /// <summary>Number of staged blobs deleted during this sweep pass across expired, cancelled, failed, and (when enabled) completed runs.</summary>
    public required int DeletedBlobs { get; init; }

    /// <summary>Number of runs whose staged blob deletion failed transiently and will be retried on a future sweep.</summary>
    public required int FailedBlobDeletes { get; init; }
}
