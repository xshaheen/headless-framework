// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;

namespace Headless.Tabular;

/// <summary>Options controlling a single tabular write or export operation.</summary>
public sealed class TabularWriteOptions
{
    /// <summary>Explicit format culture for CSV formatting. Default: <see cref="CultureInfo.InvariantCulture" />.</summary>
    public CultureInfo Culture { get; init; } = CultureInfo.InvariantCulture;

    /// <summary>Whether to emit the header row first. Default: <see langword="true" />.</summary>
    public bool IncludeHeader { get; init; } = true;

    /// <summary>Whether to write a UTF-8 byte order mark at the start of CSV output. Default: <see langword="false" />.</summary>
    public bool IncludeUtf8Bom { get; init; }

    /// <summary>Single-character CSV field delimiter (cannot be <c>\r</c>, <c>\n</c>, or <c>"</c>). Default: <c>","</c>.</summary>
    public string Delimiter { get; init; } = ",";

    /// <summary>
    /// Formula-injection defense applied to CSV text cells. Default: <see cref="TabularFormulaInjectionPolicy.Escape" />.
    /// Ignored for <c>.xlsx</c>, where all text cells are written as inline strings and never evaluated as formulas.
    /// </summary>
    public TabularFormulaInjectionPolicy FormulaInjection { get; init; } = TabularFormulaInjectionPolicy.Escape;

    /// <summary>Worksheet options used for <c>.xlsx</c> output.</summary>
    public TabularSheetOptions Sheet { get; init; } = new();
}

/// <summary>Column definition used when streaming CSV or <c>.xlsx</c> output.</summary>
public sealed record TabularColumn
{
    /// <summary>Stable logical key identifying the column.</summary>
    public required string Key { get; init; }

    /// <summary>Column header text written when headers are included. Defaults to <see cref="Key" /> when omitted.</summary>
    public string? Header { get; init; }

    /// <summary>
    /// Optional Excel custom number format code (for example, <c>"0.00"</c>, <c>"#,##0.00"</c>, or <c>"yyyy-mm-dd"</c>)
    /// applied to numeric or date cells in this column when writing <c>.xlsx</c>.
    /// </summary>
    public string? NumberFormat { get; init; }

    /// <summary>Optional <c>.xlsx</c> column width hint in Excel character units, from 0.01 to 255.</summary>
    public double? Width { get; init; }

    /// <summary>Gets the effective header text.</summary>
    public string EffectiveHeader => Header ?? Key;
}

/// <summary>Worksheet-level formatting options for streaming <c>.xlsx</c> output.</summary>
public sealed class TabularSheetOptions
{
    /// <summary>Worksheet tab name (1 to 31 characters, excluding <c>: \ / ? * [ ]</c>, control characters, leading/trailing apostrophes, and reserved <c>History</c>). Default: <c>"Sheet1"</c>.</summary>
    public string SheetName { get; set; } = "Sheet1";

    /// <summary>Sets the worksheet view to right-to-left (<c>rightToLeft="1"</c>). Default: <see langword="false" />.</summary>
    public bool RightToLeft { get; set; }

    /// <summary>Freezes the top header row when headers are written. Default: <see langword="true" />.</summary>
    public bool FreezeHeaderRow { get; set; } = true;

    /// <summary>Default Excel number format for <see cref="DateOnly" /> cells. Default: <c>"yyyy-mm-dd"</c>.</summary>
    public string DateFormat { get; set; } = "yyyy-mm-dd";

    /// <summary>Default Excel number format for <see cref="DateTime" /> and <see cref="DateTimeOffset" /> cells. Default: <c>"yyyy-mm-dd hh:mm:ss"</c>.</summary>
    public string DateTimeFormat { get; set; } = "yyyy-mm-dd hh:mm:ss";

    /// <summary>Default Excel number format for <see cref="decimal" /> cells. Default: <c>"0.00"</c>.</summary>
    public string DecimalFormat { get; set; } = "0.00";
}
