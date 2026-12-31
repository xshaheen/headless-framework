// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;

namespace Headless.Tabular;

/// <summary>Options controlling a single tabular read operation.</summary>
/// <remarks>
/// <see cref="Culture" /> always defaults to <see cref="CultureInfo.InvariantCulture" /> and never reads
/// <see cref="CultureInfo.CurrentCulture" />, so parsing does not drift with ambient request or job culture.
/// </remarks>
public sealed class TabularReadOptions
{
    /// <summary>Explicit parse culture for numbers, dates, and booleans. Default: <see cref="CultureInfo.InvariantCulture" />.</summary>
    public CultureInfo Culture { get; init; } = CultureInfo.InvariantCulture;

    /// <summary>
    /// Optional explicit text encoding for CSV input. When <see langword="null" /> (and <see cref="CodePage" /> is
    /// <see langword="null" />), the reader accepts UTF-8 (with or without BOM) and UTF-16 with BOM using strict
    /// decoding that rejects invalid bytes instead of guessing a code page.
    /// </summary>
    public Encoding? Encoding { get; init; }

    /// <summary>
    /// Optional explicit numeric code page (for example, <c>1256</c> for Windows-1256 Arabic) when the caller knows
    /// the CSV uses a legacy encoding. The host must register <c>CodePagesEncodingProvider</c> for legacy code pages.
    /// Ignored when <see cref="Encoding" /> is set.
    /// </summary>
    public int? CodePage { get; init; }

    /// <summary>Whether the sheet or file contains a header row. Default: <see langword="true" />.</summary>
    public bool HasHeaderRow { get; init; } = true;

    /// <summary>
    /// One-based file or worksheet row number where column headers begin when <see cref="HasHeaderRow" /> is
    /// <see langword="true" /> (for example, <c>2</c> when row 1 holds a grouped banner or title). Must be at least 1.
    /// In CSV, the reader takes the first non-blank record at or after this row as the header. Default: <c>1</c>.
    /// </summary>
    public int HeaderRowIndex { get; init; } = 1;

    /// <summary>
    /// Optional one-based first data row number in the file or worksheet. Must be at least 1, and greater than
    /// <see cref="HeaderRowIndex" /> when <see cref="HasHeaderRow" /> is <see langword="true" />. When
    /// <see langword="null" />, data starts at <c>HeaderRowIndex + 1</c> when <see cref="HasHeaderRow" /> is
    /// <see langword="true" />, or at <c>1</c> otherwise. Rows between the header and <see cref="StartRow" /> are
    /// skipped and numbered without appearing in <see cref="ITabularRowReader.Errors" /> or counting toward
    /// <see cref="TabularLimitsOptions.MaxRows" />.
    /// </summary>
    public int? StartRow { get; init; }

    /// <summary>
    /// Whether blank rows are skipped while preserving row numbers for subsequent rows. When <see langword="false" />,
    /// blank rows are yielded as empty rows and count toward <see cref="TabularLimitsOptions.MaxRows" />.
    /// Default: <see langword="true" />.
    /// </summary>
    public bool SkipEmptyRows { get; init; } = true;

    /// <summary>
    /// Explicit single-character CSV field delimiter (for example, <c>","</c> or <c>";"</c>). When non-null, it must be
    /// exactly one character and cannot be <c>\r</c>, <c>\n</c>, or <c>"</c> (otherwise <see cref="ArgumentException" />
    /// is thrown). When <see langword="null" />, the CSV reader honors an Excel <c>sep=</c> directive line if present
    /// and otherwise sniffs among <c>,;\t|</c>.
    /// </summary>
    public string? Delimiter { get; init; }

    /// <summary>
    /// Quoting policy applied when reading CSV files. Ignored for <c>.xlsx</c>. Default:
    /// <see cref="TabularQuoteMode.Strict" />.
    /// </summary>
    public TabularQuoteMode QuoteMode { get; init; } = TabularQuoteMode.Strict;

    /// <summary>
    /// Whether a CSV read keeps the source text of the header (<see cref="TabularCsvSource.HeaderRecord" />) and of
    /// each row (<see cref="TabularRow.RawRecord" />). Requires <see cref="TabularQuoteMode.Tolerant" />, because the
    /// other modes drop malformed records, and throws <see cref="ArgumentException" /> without it. Ignored for
    /// <c>.xlsx</c>. Default: <see langword="false" />.
    /// </summary>
    public bool IncludeRawRecords { get; init; }

    /// <summary>Optional <c>.xlsx</c> worksheet name to read. When <see langword="null" />, <see cref="SheetIndex" /> is used.</summary>
    public string? SheetName { get; init; }

    /// <summary>Zero-based <c>.xlsx</c> worksheet index to read when <see cref="SheetName" /> is <see langword="null" />. Default: 0.</summary>
    public int SheetIndex { get; init; }

    /// <summary>Whether to trim leading and trailing whitespace from string cell values. Default: <see langword="false" />.</summary>
    public bool TrimWhitespace { get; init; }

    /// <summary>
    /// Whether <see cref="TabularRowError.RawValue" /> carries the raw text of a malformed record, or the Excel error
    /// token of a formula error cell. A record's text is the whole record, so it may hold personal data. Default:
    /// <see langword="false" />.
    /// </summary>
    public bool IncludeCellValues { get; init; }

    /// <summary>
    /// Whether an <c>.xlsx</c> number reads as the number a person entered instead of its stored binary value. A whole
    /// number keeps every stored digit. A fraction is rounded to Excel's 15 significant digits, so
    /// <c>0.30000000000000004</c> reads as <c>0.3</c>. A number format made only of two or more zeros, such as
    /// <c>00000</c>, pads whole numbers with leading zeros. Dates are not affected. Default: <see langword="false" />.
    /// </summary>
    public bool FormatNumbers { get; init; }

    /// <summary>
    /// Whether an <c>.xlsx</c> boolean reads as <c>TRUE</c> or <c>FALSE</c>, as Excel shows it, instead of the
    /// same word in lower case. Default: <see langword="false" />.
    /// </summary>
    public bool UppercaseBooleans { get; init; }

    /// <summary>
    /// Whether an <c>.xlsx</c> formula error cell reads as its error text, such as <c>#N/A</c>, instead of
    /// <see langword="null" />. The cell is listed in <see cref="ITabularRowReader.Errors" /> either way. A header
    /// cell that holds an error is an empty header in both cases. Default: <see langword="false" />.
    /// </summary>
    public bool IncludeErrorText { get; init; }

    /// <summary>
    /// Whether <c>.xlsx</c> rows stored after the last row that has a value are returned. Applies only when
    /// <see cref="SkipEmptyRows" /> is <see langword="false" />. A sheet formatted far below its data can store many
    /// such rows, and each one counts toward <see cref="TabularLimitsOptions.MaxRows" />. Default:
    /// <see langword="false" />.
    /// </summary>
    public bool IncludeTrailingEmptyRows { get; init; }

    /// <summary>
    /// Optional per-open limits override. When <see langword="null" />, the configured <c>TabularOptions.Limits</c>
    /// apply. Invalid limits throw <see cref="ArgumentException" /> when opening a reader, workbook, or worksheet.
    /// </summary>
    public TabularLimitsOptions? Limits { get; init; }
}
