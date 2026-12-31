// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

#pragma warning disable CA1008 // Fix would make it worse: zero is deliberately omitted so uninitialized default values are never accepted as valid formats, outcomes, or confirm modes.

/// <summary>Supported tabular file formats. Legacy binary <c>.xls</c> is deliberately rejected.</summary>
public enum TabularFormat
{
    /// <summary>Comma- or delimiter-separated plain text (<c>.csv</c>).</summary>
    Csv = 1,

    /// <summary>Office Open XML spreadsheet workbook (<c>.xlsx</c>).</summary>
    Xlsx = 2,
}

/// <summary>Policy applied to formula-like text cells when writing CSV output.</summary>
/// <remarks>
/// Applies to CSV only. <c>.xlsx</c> writes all text cells as inline strings (<c>t="inlineStr"</c>) and never writes
/// data into formula elements or prefixes a literal apostrophe.
/// </remarks>
public enum TabularFormulaInjectionPolicy
{
    /// <summary>Write text cells unchanged.</summary>
    None = 0,

    /// <summary>Prefix text cells starting with a formula trigger character (<c>=@+-\t\r</c>) with an apostrophe.</summary>
    Escape = 1,

    /// <summary>Strip leading formula trigger characters from text cells.</summary>
    Strip = 2,

    /// <summary>Throw when a text cell begins with a formula trigger character.</summary>
    Throw = 3,
}

/// <summary>Policy for handling unescaped quotes when reading CSV files.</summary>
/// <remarks>Applies to CSV only. Ignored when reading <c>.xlsx</c> workbooks.</remarks>
public enum TabularQuoteMode
{
    /// <summary>
    /// Strict RFC 4180 quoting: records with malformed quotes (including stray quotes inside unquoted fields) are
    /// skipped and reported as <c>g:tabular_malformed_record</c>. Default.
    /// </summary>
    Strict = 0,

    /// <summary>
    /// Lenient quoting: stray unescaped quotes inside unquoted fields (for example, <c>Apt 5"</c> or <c>12" pipe</c>)
    /// are read as literal characters while preserving RFC 4180 handling for quoted fields. Records with trailing text
    /// after a closing quote or an unterminated quoted field are still reported as <c>g:tabular_malformed_record</c>.
    /// </summary>
    Lenient = 1,

    /// <summary>
    /// Tolerant quoting, with the same result as Python's <c>csv</c> module under <c>strict=False</c>: text after a
    /// closing quote is appended to the field, a quoted field left open ends at the end of the file, and a quote
    /// inside an unquoted field is a literal character. No record is reported as <c>g:tabular_malformed_record</c>.
    /// A field is quoted only when the quote is its first character, even when
    /// <see cref="TabularReadOptions.TrimWhitespace" /> is on.
    /// </summary>
    /// <remarks>
    /// A quote that is never closed takes the rest of the file into one field, so such a file can fail with
    /// <c>g:tabular_record_length_exceeded</c>.
    /// </remarks>
    Tolerant = 2,
}

/// <summary>Classification of one data row during a validate-only preview or chunk commit.</summary>
public enum TabularRowOutcome
{
    /// <summary>The row represents a new record to insert.</summary>
    New = 1,

    /// <summary>The row matches an existing record to update.</summary>
    Update = 2,

    /// <summary>The row requires no change and is skipped.</summary>
    Skip = 3,

    /// <summary>The row failed parsing or validation and carries one or more <see cref="TabularRowError" /> entries.</summary>
    Invalid = 4,
}

/// <summary>Lifecycle status of a persisted tabular import run.</summary>
public enum TabularImportStatus
{
    /// <summary>The uploaded file is staged in blob storage with its SHA-256 digest and awaiting preview.</summary>
    Staged = 0,

    /// <summary>The validate-only preview completed and the run may be confirmed until <c>ExpiresAt</c>.</summary>
    Previewed = 1,

    /// <summary>Confirmation has been accepted and chunked execution is queued or running.</summary>
    Confirming = 2,

    /// <summary>Every chunk committed and the import run settled cleanly.</summary>
    Completed = 3,

    /// <summary>Confirmation failed terminally.</summary>
    Failed = 4,

    /// <summary>The staged or previewed run expired before confirmation and was swept.</summary>
    Expired = 5,

    /// <summary>The run was explicitly cancelled before completion.</summary>
    Cancelled = 6,
}

/// <summary>Execution mode used to run a confirmed tabular import.</summary>
public enum TabularConfirmMode
{
    /// <summary>Run chunk commits inline in the current call.</summary>
    Inline = 1,

    /// <summary>Dispatch chunk execution as a Headless background job (<c>tabular.import-confirm</c>).</summary>
    Job = 2,

    /// <summary>Dispatch chunk execution through the Headless Messaging outbox queue (<c>tabular.import-confirm</c>).</summary>
    Outbox = 3,
}
#pragma warning restore CA1008
