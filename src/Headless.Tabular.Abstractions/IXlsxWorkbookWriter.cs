// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Runtime.InteropServices;

namespace Headless.Tabular;

/// <summary>
/// Zero-dependency streaming multi-sheet <c>.xlsx</c> workbook and template writer supporting multiple sheets, sheet
/// visibility, workbook defined names, list data validations, merged cells, declarative styles, auto-estimated column
/// widths, custom row heights, and explicit opt-in formula cells.
/// </summary>
[PublicAPI]
public interface IXlsxWorkbookWriter
{
    /// <summary>Writes <paramref name="workbook" /> into <paramref name="destination" /> (including non-seekable HTTP streams).</summary>
    ValueTask WriteAsync(
        Stream destination,
        XlsxWorkbookDocument workbook,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Declarative description of a multi-sheet <c>.xlsx</c> workbook.</summary>
[PublicAPI]
public sealed record XlsxWorkbookDocument
{
    /// <summary>Ordered worksheets to write into the workbook. Must contain at least one visible worksheet.</summary>
    public required IReadOnlyList<XlsxWorksheetDefinition> Worksheets { get; init; }

    /// <summary>Optional workbook-scoped defined names (for example, lookup ranges referenced by list dropdowns).</summary>
    public IReadOnlyList<XlsxDefinedName> DefinedNames { get; init; } = [];

    /// <summary>Culture used when formatting invariant values or fallback text. Default: <see cref="CultureInfo.InvariantCulture" />.</summary>
    public CultureInfo Culture { get; init; } = CultureInfo.InvariantCulture;
}

/// <summary>Worksheet visibility state in OOXML (<c>sheet/@state</c>).</summary>
[PublicAPI]
public enum XlsxWorksheetVisibility
{
    /// <summary>Normal visible worksheet.</summary>
    Visible = 0,

    /// <summary>Hidden worksheet (<c>state="hidden"</c>); users can unhide it in Excel.</summary>
    Hidden = 1,

    /// <summary>Very hidden worksheet (<c>state="veryHidden"</c>); hidden from Excel's standard unhide dialog (ideal for <c>_meta</c> or <c>_lists</c>).</summary>
    VeryHidden = 2,
}

/// <summary>Horizontal alignment in an <c>.xlsx</c> cell style.</summary>
[PublicAPI]
public enum XlsxHorizontalAlignment
{
    /// <summary>Excel default alignment for the cell's data type.</summary>
    General = 0,

    /// <summary>Left-aligned.</summary>
    Left = 1,

    /// <summary>Centered.</summary>
    Center = 2,

    /// <summary>Right-aligned.</summary>
    Right = 3,
}

/// <summary>Vertical alignment in an <c>.xlsx</c> cell style.</summary>
[PublicAPI]
public enum XlsxVerticalAlignment
{
    /// <summary>Bottom-aligned (Excel default).</summary>
    Bottom = 0,

    /// <summary>Vertically centered.</summary>
    Center = 1,

    /// <summary>Top-aligned.</summary>
    Top = 2,
}

/// <summary>Declarative definition of a single worksheet inside an <see cref="XlsxWorkbookDocument" />.</summary>
[PublicAPI]
public sealed record XlsxWorksheetDefinition
{
    /// <summary>Worksheet tab name (1 to 31 characters, excluding <c>: \ / ? * [ ]</c>, control characters, leading/trailing apostrophes, and reserved <c>History</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Worksheet visibility (<see cref="XlsxWorksheetVisibility.Visible" />, <see cref="XlsxWorksheetVisibility.Hidden" />, or <see cref="XlsxWorksheetVisibility.VeryHidden" />).</summary>
    public XlsxWorksheetVisibility Visibility { get; init; } = XlsxWorksheetVisibility.Visible;

    /// <summary>Sets <c>sheetView rightToLeft="1"</c> for Arabic and other RTL layouts.</summary>
    public bool RightToLeft { get; init; }

    /// <summary>Number of top rows to freeze (for example, <c>1</c> for a header row or <c>2</c> for a grouped banner + header row).</summary>
    public int FreezeRows { get; init; }

    /// <summary>Number of leading columns to freeze.</summary>
    public int FreezeColumns { get; init; }

    /// <summary>Optional column definitions (widths, number formats, visibility, auto-fit caps).</summary>
    public IReadOnlyList<XlsxColumnDefinition> Columns { get; init; } = [];

    /// <summary>Optional merged cell ranges (for grouped header banners or sheet titles).</summary>
    public IReadOnlyList<XlsxMergedRange> MergedCells { get; init; } = [];

    /// <summary>Optional list data validations (Excel dropdowns).</summary>
    public IReadOnlyList<XlsxDataValidation> DataValidations { get; init; } = [];

    /// <summary>In-memory rows to write into the worksheet. Mutually exclusive with <see cref="AsyncRows" />.</summary>
    public IReadOnlyList<XlsxRowDefinition>? Rows { get; init; }

    /// <summary>Streaming rows to write into the worksheet without buffering. Mutually exclusive with <see cref="Rows" />.</summary>
    public IAsyncEnumerable<XlsxRowDefinition>? AsyncRows { get; init; }

    /// <summary>
    /// Estimates column widths automatically from cell contents when <see cref="Rows" /> is provided, ignoring Unicode
    /// combining marks (such as Arabic harakat). Ignored for <see cref="AsyncRows" /> unless explicit column widths are set.
    /// </summary>
    public bool AutoFitColumns { get; init; }

    /// <summary>Default row height in points applied to rows with wrapped text when <see cref="XlsxRowDefinition.Height" /> is not set. Default: <see langword="true" />.</summary>
    public bool AutoEstimateWrappedRowHeights { get; init; } = true;
}

/// <summary>Column formatting and width configuration for a worksheet.</summary>
[PublicAPI]
public sealed record XlsxColumnDefinition
{
    /// <summary>Optional explicit Excel column width in character units, from 0.01 to 255. Overrides auto-fit when set.</summary>
    public double? Width { get; init; }

    /// <summary>Minimum auto-fitted width when auto-fitting is enabled (from 0.01 to 255, <c>&lt;= MaxWidth</c>). Default: <c>8</c>.</summary>
    public double MinWidth { get; init; } = 8;

    /// <summary>Maximum auto-fitted width when auto-fitting is enabled (from 0.01 to 255, <c>&gt;= MinWidth</c>). Default: <c>60</c>.</summary>
    public double MaxWidth { get; init; } = 60;

    /// <summary>Optional default OOXML number format applied to cells in this column (for example, <c>"#,##0.00"</c> or <c>"yyyy-mm-dd"</c>).</summary>
    public string? NumberFormat { get; init; }

    /// <summary>Whether the column is hidden (<c>hidden="1"</c>).</summary>
    public bool Hidden { get; init; }
}

/// <summary>Row definition in an <see cref="XlsxWorksheetDefinition" />.</summary>
[PublicAPI]
public sealed record XlsxRowDefinition
{
    /// <summary>Ordered cells in the row (column 1 = index 0).</summary>
    public required IReadOnlyList<XlsxCellDefinition> Cells { get; init; }

    /// <summary>Optional explicit row height in points (<c>ht</c> with <c>customHeight="1"</c>), from 0.01 to 409.</summary>
    public double? Height { get; init; }

    /// <summary>Optional default style applied to cells in this row unless overridden at the cell level (ideal for header bands or error/valid row highlighting).</summary>
    public XlsxCellStyle? RowStyle { get; init; }

    /// <summary>Whether the row is hidden (<c>hidden="1"</c>).</summary>
    public bool Hidden { get; init; }

    /// <summary>Creates a row from typed <see cref="TabularCellValue" /> values with optional row style and height.</summary>
    public static XlsxRowDefinition FromValues(
        IReadOnlyList<TabularCellValue> values,
        XlsxCellStyle? rowStyle = null,
        double? height = null,
        bool hidden = false
    )
    {
        var cells = new XlsxCellDefinition[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            cells[i] = new XlsxCellDefinition { Value = values[i] };
        }

        return new XlsxRowDefinition
        {
            Cells = cells,
            RowStyle = rowStyle,
            Height = height,
            Hidden = hidden,
        };
    }
}

/// <summary>Single cell inside an <see cref="XlsxRowDefinition" />.</summary>
[PublicAPI]
public sealed record XlsxCellDefinition
{
    /// <summary>Typed value (or opt-in <see cref="TabularCellValue.Formula" />).</summary>
    public TabularCellValue Value { get; init; }

    /// <summary>Optional cell-level style overriding <see cref="XlsxRowDefinition.RowStyle" />.</summary>
    public XlsxCellStyle? Style { get; init; }

    /// <summary>Optional cell-level OOXML number format overriding style and column defaults.</summary>
    public string? NumberFormat { get; init; }
}

/// <summary>Declarative, value-equatable cell style deduplicated into <c>xl/styles.xml</c>.</summary>
[PublicAPI]
public sealed record XlsxCellStyle
{
    /// <summary>Bold font weight.</summary>
    public bool Bold { get; init; }

    /// <summary>Italic font style.</summary>
    public bool Italic { get; init; }

    /// <summary>Optional font size in points, from 1 to 409. Default: <c>11</c>.</summary>
    public double? FontSize { get; init; }

    /// <summary>Optional font family name. Default: <c>"Calibri"</c>.</summary>
    public string? FontName { get; init; }

    /// <summary>Optional font color as 6-digit RGB (<c>"FFFFFF"</c>) or 8-digit ARGB (<c>"FFFFFFFF"</c>), with or without leading <c>'#'</c>.</summary>
    public string? FontColorHex { get; init; }

    /// <summary>Optional solid background fill color as 6-digit RGB (<c>"FCE8E6"</c>) or 8-digit ARGB, with or without leading <c>'#'</c>.</summary>
    public string? FillColorHex { get; init; }

    /// <summary>Enables text wrapping inside the cell.</summary>
    public bool WrapText { get; init; }

    /// <summary>Horizontal text alignment.</summary>
    public XlsxHorizontalAlignment HorizontalAlignment { get; init; } = XlsxHorizontalAlignment.General;

    /// <summary>Vertical text alignment.</summary>
    public XlsxVerticalAlignment VerticalAlignment { get; init; } = XlsxVerticalAlignment.Bottom;

    /// <summary>Applies thin borders around all four cell edges.</summary>
    public bool ThinBorder { get; init; }

    /// <summary>Optional border color hex (default <c>"D9D9D9"</c> when <see cref="ThinBorder" /> is <see langword="true" />).</summary>
    public string? BorderColorHex { get; init; }

    /// <summary>Optional OOXML number format string.</summary>
    public string? NumberFormat { get; init; }
}

/// <summary>
/// A rectangular merged cell range inside a worksheet (1-based inclusive row and column indices). A range of one
/// cell has nothing to merge and is left out of the file.
/// </summary>
[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public readonly record struct XlsxMergedRange(int StartRow, int StartColumn, int EndRow, int EndColumn);

/// <summary>Worksheet list data validation (<c>&lt;dataValidation type="list"&gt;</c>) for Excel dropdowns.</summary>
[PublicAPI]
public sealed record XlsxDataValidation
{
    /// <summary>
    /// Target cell ranges in A1 notation, separated by spaces (for example, <c>"C3:C500"</c> or <c>"B3:B1000 D3:D1000"</c>).
    /// A <c>$</c> before a column or a row is dropped, and a whole column (<c>A:A</c>) or row (<c>1:3</c>) is written as
    /// the cells it spans.
    /// </summary>
    public required string Sqref { get; init; }

    /// <summary>
    /// List formula expression (for example, a defined name <c>"=Categories"</c>, a cross-sheet range
    /// <c>"'_lists'!$A$2:$A$25"</c>, or an inline list <c>"\"Active,Inactive\""</c>).
    /// </summary>
    public required string Formula1 { get; init; }

    /// <summary>Allows blank cells. Default: <see langword="true" />.</summary>
    public bool AllowBlank { get; init; } = true;

    /// <summary>Displays Excel's error alert when an invalid value is entered. Default: <see langword="true" />.</summary>
    public bool ShowErrorMessage { get; init; } = true;

    /// <summary>Optional error alert title.</summary>
    public string? ErrorTitle { get; init; }

    /// <summary>Optional error alert body.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Optional input prompt title shown when the cell is selected.</summary>
    public string? PromptTitle { get; init; }

    /// <summary>Optional input prompt message shown when the cell is selected.</summary>
    public string? PromptMessage { get; init; }
}

/// <summary>Workbook-level defined name (<c>&lt;definedNames&gt;&lt;definedName&gt;</c>).</summary>
[PublicAPI]
public sealed record XlsxDefinedName
{
    /// <summary>Valid Excel defined name identifier (for example, <c>"Lookup_Categories"</c>).</summary>
    public required string Name { get; init; }

    /// <summary>Formula or cell range reference (for example, <c>"'_lists'!$A$2:$A$50"</c>). A leading <c>'='</c> is stripped automatically.</summary>
    public required string Formula { get; init; }

    /// <summary>Optional zero-based local sheet index; when <see langword="null" />, the name is workbook-scoped.</summary>
    public int? LocalSheetId { get; init; }

    /// <summary>Whether the defined name is hidden in Excel's Name Manager.</summary>
    public bool Hidden { get; init; }
}
