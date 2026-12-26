// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Headless.Checks;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// Zero-dependency streaming multi-sheet <c>.xlsx</c> workbook and template writer over BCL <see cref="ZipArchive" />
/// and <see cref="XmlWriter" />.
/// </summary>
/// <remarks>
/// Writes worksheets before <c>xl/styles.xml</c> so declarative cell/row styles are deduplicated even for
/// <see cref="XlsxWorksheetDefinition.AsyncRows" /> streaming sheets without buffering rows in memory.
/// </remarks>
internal sealed class XlsxWorkbookWriter : IXlsxWorkbookWriter
{
    private const string _SpreadsheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string _RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string _PackageRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string _ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const int _FirstCustomNumFmtId = 164;

    private static readonly UTF8Encoding _Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public async ValueTask WriteAsync(
        Stream destination,
        XlsxWorkbookDocument workbook,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(destination);
        Argument.IsNotNull(workbook);
        Argument.IsNotNull(workbook.Worksheets);

        if (workbook.Worksheets.Count == 0)
        {
            throw new ArgumentException("Workbook must contain at least one worksheet.", nameof(workbook));
        }

        var styles = new StyleRegistry();
        var (validatedNames, firstVisibleIndex) = _ValidateWorkbook(workbook, styles);

#pragma warning disable CA2000 // Disposed below, but only after a complete write: disposing writes the central directory, which would make a cut-off file look complete and could hide the first exception.
        var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true, _Utf8NoBom);
#pragma warning restore CA2000

        await _WriteContentTypesAsync(archive, workbook.Worksheets.Count, cancellationToken).ConfigureAwait(false);
        await _WriteRootRelsAsync(archive, cancellationToken).ConfigureAwait(false);
        await _WriteWorkbookRelsAsync(archive, workbook.Worksheets.Count, cancellationToken).ConfigureAwait(false);
        await _WriteWorkbookXmlAsync(archive, workbook, validatedNames, firstVisibleIndex, cancellationToken)
            .ConfigureAwait(false);

        for (var i = 0; i < workbook.Worksheets.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sheet = workbook.Worksheets[i];
            var entryPath = $"xl/worksheets/sheet{(i + 1).ToString(CultureInfo.InvariantCulture)}.xml";
            var isTabSelected = i == firstVisibleIndex;

            await _WriteWorksheetAsync(archive, entryPath, sheet, isTabSelected, styles, cancellationToken)
                .ConfigureAwait(false);
        }

        // Write xl/styles.xml last so styles discovered dynamically during AsyncRows streaming are included.
        await _WriteStylesXmlAsync(archive, styles, cancellationToken).ConfigureAwait(false);
        await archive.DisposeAsync().ConfigureAwait(false);
    }

    private static (string[] ValidatedNames, int FirstVisibleIndex) _ValidateWorkbook(
        XlsxWorkbookDocument workbook,
        StyleRegistry styles
    )
    {
        var worksheets = workbook.Worksheets;
        var names = new string[worksheets.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var firstVisibleIndex = -1;

        for (var i = 0; i < worksheets.Count; i++)
        {
            var sheet = worksheets[i];
            Argument.IsNotNull(sheet);

            if (sheet.Rows is not null && sheet.AsyncRows is not null)
            {
                throw new ArgumentException(
                    $"Worksheet '{sheet.Name}' cannot specify both Rows and AsyncRows.",
                    nameof(workbook)
                );
            }

            if (
                sheet.FreezeRows < 0
                || sheet.FreezeRows >= XlsxTabularWriter.MaxExcelRows
                || sheet.FreezeColumns < 0
                || sheet.FreezeColumns >= XlsxTabularWriter.MaxExcelColumns
            )
            {
                throw new ArgumentOutOfRangeException(
                    nameof(workbook),
                    $"FreezeRows must be in [0, {(XlsxTabularWriter.MaxExcelRows - 1).ToString(CultureInfo.InvariantCulture)}] and FreezeColumns must be in [0, {(XlsxTabularWriter.MaxExcelColumns - 1).ToString(CultureInfo.InvariantCulture)}]."
                );
            }

            var name = XlsxTabularWriter.ValidateSheetName(sheet.Name, nameof(workbook));
            if (!seen.Add(name))
            {
                throw new ArgumentException($"Duplicate worksheet name '{name}'.", nameof(workbook));
            }

            if (firstVisibleIndex < 0 && sheet.Visibility == XlsxWorksheetVisibility.Visible)
            {
                firstVisibleIndex = i;
            }

            Argument.IsNotNull(sheet.Columns);
            if (sheet.Columns.Count > XlsxTabularWriter.MaxExcelColumns)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(workbook),
                    $"Worksheet '{name}' exceeds Excel's maximum of {XlsxTabularWriter.MaxExcelColumns.ToString(CultureInfo.InvariantCulture)} columns."
                );
            }

            foreach (var column in sheet.Columns)
            {
                Argument.IsNotNull(column);
                XlsxTabularWriter.EnsureColumnWidth(column.Width, "Width must be from 0.01 to 255.", nameof(workbook));
                XlsxTabularWriter.EnsureColumnWidth(
                    column.MinWidth,
                    "MinWidth must be from 0.01 to 255.",
                    nameof(workbook)
                );
                XlsxTabularWriter.EnsureColumnWidth(
                    column.MaxWidth,
                    "MaxWidth must be from 0.01 to 255.",
                    nameof(workbook)
                );
                Argument.IsLessThanOrEqualTo(
                    column.MinWidth,
                    column.MaxWidth,
                    "MinWidth must not be greater than MaxWidth.",
                    nameof(workbook)
                );
            }

            Argument.IsNotNull(sheet.MergedCells);
            _ValidateMergedCells(sheet.MergedCells);

            Argument.IsNotNull(sheet.DataValidations);
            _ValidateDataValidations(sheet.DataValidations);

            if (sheet.Rows is not null)
            {
                if (sheet.Rows.Count > XlsxTabularWriter.MaxExcelRows)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(workbook),
                        $"Worksheet '{name}' exceeds Excel's maximum of {XlsxTabularWriter.MaxExcelRows.ToString(CultureInfo.InvariantCulture)} rows."
                    );
                }

                for (var r = 0; r < sheet.Rows.Count; r++)
                {
                    _ValidateRow(sheet.Rows[r], r + 1, name, styles);
                }
            }

            names[i] = name;
        }

        if (firstVisibleIndex < 0)
        {
            throw new ArgumentException("Workbook must contain at least one visible worksheet.", nameof(workbook));
        }

        Argument.IsNotNull(workbook.DefinedNames);
        var seenDefinedNames = new HashSet<(string Name, int? LocalSheetId)>();
        foreach (var definedName in workbook.DefinedNames)
        {
            Argument.IsNotNull(definedName);
            var identifier = _ValidateDefinedNameIdentifier(definedName.Name);

            if (definedName.LocalSheetId is { } localSheetId && (localSheetId < 0 || localSheetId >= worksheets.Count))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(workbook),
                    $"DefinedName '{identifier}' LocalSheetId {localSheetId.ToString(CultureInfo.InvariantCulture)} is out of range."
                );
            }

            if (!seenDefinedNames.Add((identifier.ToUpperInvariant(), definedName.LocalSheetId)))
            {
                throw new ArgumentException($"Duplicate defined name '{identifier}'.", nameof(workbook));
            }

            _ValidateFormula(definedName.Formula, $"DefinedName '{identifier}' formula");
        }

        return (names, firstVisibleIndex);
    }

    /// <summary>Checks one row: before the first byte for <c>Rows</c>, and as each row arrives for <c>AsyncRows</c>.</summary>
    private static void _ValidateRow(XlsxRowDefinition row, int rowNumber, string sheetName, StyleRegistry styles)
    {
        Argument.IsNotNull(row);
        Argument.IsNotNull(row.Cells);
        if (row.Cells.Count > XlsxTabularWriter.MaxExcelColumns)
        {
            throw new ArgumentOutOfRangeException(
                nameof(row),
                $"Row {rowNumber.ToString(CultureInfo.InvariantCulture)} in worksheet '{sheetName}' exceeds Excel's maximum of {XlsxTabularWriter.MaxExcelColumns.ToString(CultureInfo.InvariantCulture)} columns."
            );
        }

        XlsxTabularWriter.EnsureSize(
            row.Height,
            XlsxTabularWriter.MinExcelSize,
            XlsxTabularWriter.MaxExcelRowHeight,
            "Row height must be from 0.01 to 409 points.",
            nameof(row)
        );
        styles.EnsureValid(row.RowStyle);
        foreach (var cell in row.Cells)
        {
            Argument.IsNotNull(cell);
            styles.EnsureValid(cell.Style);
        }
    }

    private static void _ValidateMergedCells(IReadOnlyList<XlsxMergedRange> mergedCells)
    {
        for (var i = 0; i < mergedCells.Count; i++)
        {
            var range = mergedCells[i];
            if (
                range.StartRow < 1
                || range.EndRow > XlsxTabularWriter.MaxExcelRows
                || range.EndRow < range.StartRow
                || range.StartColumn < 1
                || range.EndColumn > XlsxTabularWriter.MaxExcelColumns
                || range.EndColumn < range.StartColumn
            )
            {
                throw new ArgumentOutOfRangeException(
                    nameof(mergedCells),
                    "Merged cell range is invalid or exceeds Excel grid bounds."
                );
            }
        }

        if (mergedCells.Count < 2)
        {
            return;
        }

        var sorted = mergedCells.ToArray();
        Array.Sort(sorted, static (a, b) =>
        {
            var rowCmp = a.StartRow.CompareTo(b.StartRow);
            return rowCmp != 0 ? rowCmp : a.StartColumn.CompareTo(b.StartColumn);
        });

        for (var i = 0; i < sorted.Length; i++)
        {
            var a = sorted[i];
            for (var j = i + 1; j < sorted.Length && sorted[j].StartRow <= a.EndRow; j++)
            {
                var b = sorted[j];
                if (a.StartColumn <= b.EndColumn && b.StartColumn <= a.EndColumn)
                {
                    throw new ArgumentException(
                        $"Merged cell ranges {_RangeRef(a.StartRow, a.StartColumn, a.EndRow, a.EndColumn)} and {_RangeRef(b.StartRow, b.StartColumn, b.EndRow, b.EndColumn)} overlap.",
                        nameof(mergedCells)
                    );
                }
            }
        }
    }

    private static void _ValidateDataValidations(IReadOnlyList<XlsxDataValidation> validations)
    {
        foreach (var validation in validations)
        {
            Argument.IsNotNull(validation);
            _ = _NormalizeSqref(validation.Sqref);
            _ = _ValidateFormula(validation.Formula1, "Data validation Formula1");
        }
    }

    /// <summary>Returns the ranges in the plain A1 form a data validation stores, and refuses one outside Excel's grid.</summary>
    private static string _NormalizeSqref(string sqref)
    {
        Argument.IsNotNullOrWhiteSpace(sqref);

        var ranges = sqref.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < ranges.Length; i++)
        {
            ranges[i] = _NormalizeRange(ranges[i]);
        }

        return string.Join(' ', ranges);
    }

    private static string _NormalizeRange(string range)
    {
        var corners = range.Split(':');
        for (var i = 0; i < corners.Length; i++)
        {
            corners[i] = _DropAnchors(corners[i]);
        }

        if (corners is [var first, var last])
        {
            // A data validation stores cells only, so a whole column (A:C) or row (1:3) becomes the cells it spans.
            if (first.All(char.IsAsciiLetter) && last.All(char.IsAsciiLetter))
            {
                corners = [first + "1", last + XlsxTabularWriter.MaxExcelRows.ToString(CultureInfo.InvariantCulture)];
            }
            else if (first.All(char.IsAsciiDigit) && last.All(char.IsAsciiDigit))
            {
                corners = ["A" + first, "XFD" + last];
            }
        }

        if (
            corners.Length > 2
            || !_TryParseCellRef(corners[0], out var startColumn, out var startRow)
            || !_TryParseCellRef(corners[^1], out var endColumn, out var endRow)
            || endColumn < startColumn
            || endRow < startRow
        )
        {
            throw new ArgumentException($"'{range}' is not a cell range inside Excel's grid.", nameof(range));
        }

        return corners.Length == 1
            ? XlsxTabularWriter.CellRef(startColumn - 1, startRow)
            : _RangeRef(startRow, startColumn, endRow, endColumn);
    }

    /// <summary>
    /// Drops the <c>$</c> that may stand before the column and before the row of a corner (<c>$A$1</c>). Any other
    /// <c>$</c> stays, so the corner does not parse.
    /// </summary>
    private static string _DropAnchors(string corner)
    {
        var text = corner is ['$', ..] ? corner[1..] : corner;
        var row = text.AsSpan().IndexOfAnyInRange('0', '9');
        return row > 1 && text[row - 1] == '$' ? text.Remove(row - 1, 1) : text;
    }

    private static string _RangeRef(int startRow, int startColumn, int endRow, int endColumn) =>
        $"{XlsxTabularWriter.CellRef(startColumn - 1, startRow)}:{XlsxTabularWriter.CellRef(endColumn - 1, endRow)}";

    private static string _ValidateDefinedNameIdentifier(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);

        var trimmed = name.Trim();
        if (trimmed.Length > 255 || XlsxTabularWriter.HasIllegalXmlOrControlChars(trimmed))
        {
            throw new ArgumentException(
                "Defined name must be at most 255 characters, without control characters or illegal XML characters.",
                nameof(name)
            );
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            // Excel takes the letters of every script, with their combining marks, so only ASCII is checked one by one.
            var c = trimmed[i];
            var isAllowed = char.IsAscii(c)
                ? char.IsAsciiLetter(c) || c is '_' or '\\' || (i > 0 && (char.IsAsciiDigit(c) || c is '.' or '?'))
                : !char.IsWhiteSpace(c);

            if (!isAllowed)
            {
                throw new ArgumentException(
                    $"Defined name '{trimmed}' must start with a letter, underscore, or backslash, and cannot contain '{c}' at position {(i + 1).ToString(CultureInfo.InvariantCulture)}.",
                    nameof(name)
                );
            }
        }

        if (_TryParseCellRef(trimmed, out _, out _) || _IsR1C1Reference(trimmed))
        {
            throw new ArgumentException($"Defined name '{trimmed}' reads as a cell reference.", nameof(name));
        }

        return trimmed;
    }

    /// <summary>Tells whether a name reads as a cell in R1C1 notation: <c>R1C1</c>, <c>R1C</c>, <c>RC</c>, <c>R</c>, or <c>C</c>.</summary>
    private static bool _IsR1C1Reference(ReadOnlySpan<char> name)
    {
        if (name is ['R' or 'r', .. var afterRow])
        {
            name = skipNumber(afterRow, XlsxTabularWriter.MaxExcelRows);
        }

        if (name is ['C' or 'c', .. var afterColumn])
        {
            name = skipNumber(afterColumn, XlsxTabularWriter.MaxExcelColumns);
        }

        return name.IsEmpty;

        static ReadOnlySpan<char> skipNumber(ReadOnlySpan<char> text, int max)
        {
            var rest = text.TrimStart("0123456789");
            var digits = text[..^rest.Length];

            return
                int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= max
                ? rest
                : text;
        }
    }

    private static string _ValidateFormula(string formula, string label)
    {
        Argument.IsNotNullOrWhiteSpace(formula);
        var sanitized = XlsxTabularWriter.SanitizeXmlString(_StripLeadingEquals(formula)).Trim();
        if (sanitized.Length == 0)
        {
            throw new ArgumentException($"{label} must not be empty.", nameof(formula));
        }

        return sanitized;
    }

    private static bool _TryParseCellRef(ReadOnlySpan<char> token, out int col, out int row)
    {
        col = 0;
        row = 0;
        if (token.IsEmpty)
        {
            return false;
        }

        var i = 0;
        while (i < token.Length && char.IsAsciiLetter(token[i]))
        {
            if (i == 3)
            {
                return false;
            }

            var upper = char.ToUpperInvariant(token[i]);
            col = (col * 26) + upper - 'A' + 1;
            i++;
        }

        if (i == 0 || col > XlsxTabularWriter.MaxExcelColumns || i >= token.Length)
        {
            return false;
        }

        if (token[i] is < '1' or > '9')
        {
            return false;
        }

        var rowDigits = token[i..];
        if (rowDigits.Length > 7)
        {
            return false;
        }

        for (var d = 0; d < rowDigits.Length; d++)
        {
            var c = rowDigits[d];
            if (c is < '0' or > '9')
            {
                return false;
            }

            row = (row * 10) + (c - '0');
        }

        return row is >= 1 and <= XlsxTabularWriter.MaxExcelRows;
    }

    private static XmlWriter _CreateXmlWriter(Stream stream)
    {
        return XmlWriter.Create(
            stream,
            new XmlWriterSettings
            {
                Encoding = _Utf8NoBom,
                Indent = false,
                OmitXmlDeclaration = false,
                Async = true,
                CloseOutput = false,
                CheckCharacters = false,
            }
        );
    }

    private static Task _Start(XmlWriter xml, string localName, string ns) =>
        xml.WriteStartElementAsync(prefix: null, localName, ns);

    private static Task _Attr(XmlWriter xml, string localName, string value) =>
        xml.WriteAttributeStringAsync(prefix: null, localName, ns: null, value);

    private static async ValueTask _WriteEntryAsync(
        ZipArchive archive,
        string entryPath,
        Func<XmlWriter, Task> write,
        CancellationToken cancellationToken
    )
    {
        var entry = XlsxArchive.CreateEntry(archive, entryPath);
        await using var stream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var xml = _CreateXmlWriter(stream);
        await write(xml).ConfigureAwait(false);
        await xml.FlushAsync().ConfigureAwait(false);
    }

    private static ValueTask _WriteContentTypesAsync(
        ZipArchive archive,
        int worksheetCount,
        CancellationToken cancellationToken
    )
    {
        return _WriteEntryAsync(
            archive,
            "[Content_Types].xml",
            async xml =>
            {
                await xml.WriteStartDocumentAsync().ConfigureAwait(false);
                await _Start(xml, "Types", _ContentTypesNs).ConfigureAwait(false);

                await _Start(xml, "Default", _ContentTypesNs).ConfigureAwait(false);
                await _Attr(xml, "Extension", "rels").ConfigureAwait(false);
                await _Attr(xml, "ContentType", "application/vnd.openxmlformats-package.relationships+xml")
                    .ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);

                await _Start(xml, "Default", _ContentTypesNs).ConfigureAwait(false);
                await _Attr(xml, "Extension", "xml").ConfigureAwait(false);
                await _Attr(xml, "ContentType", "application/xml").ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);

                await _WriteOverrideAsync(
                        xml,
                        "/xl/workbook.xml",
                        "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"
                    )
                    .ConfigureAwait(false);

                for (var i = 1; i <= worksheetCount; i++)
                {
                    await _WriteOverrideAsync(
                            xml,
                            $"/xl/worksheets/sheet{i.ToString(CultureInfo.InvariantCulture)}.xml",
                            "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"
                        )
                        .ConfigureAwait(false);
                }

                await _WriteOverrideAsync(
                        xml,
                        "/xl/styles.xml",
                        "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"
                    )
                    .ConfigureAwait(false);

                await xml.WriteEndElementAsync().ConfigureAwait(false);
                await xml.WriteEndDocumentAsync().ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private static async Task _WriteOverrideAsync(XmlWriter xml, string partName, string contentType)
    {
        await _Start(xml, "Override", _ContentTypesNs).ConfigureAwait(false);
        await _Attr(xml, "PartName", partName).ConfigureAwait(false);
        await _Attr(xml, "ContentType", contentType).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static ValueTask _WriteRootRelsAsync(ZipArchive archive, CancellationToken cancellationToken)
    {
        return _WriteEntryAsync(
            archive,
            "_rels/.rels",
            static async xml =>
            {
                await xml.WriteStartDocumentAsync().ConfigureAwait(false);
                await _Start(xml, "Relationships", _PackageRelNs).ConfigureAwait(false);
                await _Start(xml, "Relationship", _PackageRelNs).ConfigureAwait(false);
                await _Attr(xml, "Id", "rId1").ConfigureAwait(false);
                await _Attr(
                        xml,
                        "Type",
                        "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"
                    )
                    .ConfigureAwait(false);
                await _Attr(xml, "Target", "xl/workbook.xml").ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
                await xml.WriteEndDocumentAsync().ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private static ValueTask _WriteWorkbookRelsAsync(
        ZipArchive archive,
        int worksheetCount,
        CancellationToken cancellationToken
    )
    {
        return _WriteEntryAsync(
            archive,
            "xl/_rels/workbook.xml.rels",
            async xml =>
            {
                await xml.WriteStartDocumentAsync().ConfigureAwait(false);
                await _Start(xml, "Relationships", _PackageRelNs).ConfigureAwait(false);

                for (var i = 1; i <= worksheetCount; i++)
                {
                    var idx = i.ToString(CultureInfo.InvariantCulture);
                    await _Start(xml, "Relationship", _PackageRelNs).ConfigureAwait(false);
                    await _Attr(xml, "Id", $"rId{idx}").ConfigureAwait(false);
                    await _Attr(
                            xml,
                            "Type",
                            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"
                        )
                        .ConfigureAwait(false);
                    await _Attr(xml, "Target", $"worksheets/sheet{idx}.xml").ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                }

                await _Start(xml, "Relationship", _PackageRelNs).ConfigureAwait(false);
                await _Attr(xml, "Id", $"rId{(worksheetCount + 1).ToString(CultureInfo.InvariantCulture)}")
                    .ConfigureAwait(false);
                await _Attr(xml, "Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles")
                    .ConfigureAwait(false);
                await _Attr(xml, "Target", "styles.xml").ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);

                await xml.WriteEndElementAsync().ConfigureAwait(false);
                await xml.WriteEndDocumentAsync().ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private static ValueTask _WriteWorkbookXmlAsync(
        ZipArchive archive,
        XlsxWorkbookDocument workbook,
        string[] validatedNames,
        int firstVisibleIndex,
        CancellationToken cancellationToken
    )
    {
        return _WriteEntryAsync(
            archive,
            "xl/workbook.xml",
            async xml =>
            {
                await xml.WriteStartDocumentAsync().ConfigureAwait(false);
                await _Start(xml, "workbook", _SpreadsheetNs).ConfigureAwait(false);
                await xml.WriteAttributeStringAsync("xmlns", "r", ns: null, _RelNs).ConfigureAwait(false);

                if (firstVisibleIndex > 0)
                {
                    await _Start(xml, "bookViews", _SpreadsheetNs).ConfigureAwait(false);
                    await _Start(xml, "workbookView", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "activeTab", firstVisibleIndex.ToString(CultureInfo.InvariantCulture))
                        .ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false); // workbookView
                    await xml.WriteEndElementAsync().ConfigureAwait(false); // bookViews
                }

                await _Start(xml, "sheets", _SpreadsheetNs).ConfigureAwait(false);
                for (var i = 0; i < workbook.Worksheets.Count; i++)
                {
                    var sheet = workbook.Worksheets[i];
                    var id = (i + 1).ToString(CultureInfo.InvariantCulture);

                    await _Start(xml, "sheet", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "name", XlsxTabularWriter.EncodeXstring(validatedNames[i])).ConfigureAwait(false);
                    await _Attr(xml, "sheetId", id).ConfigureAwait(false);

                    if (sheet.Visibility == XlsxWorksheetVisibility.Hidden)
                    {
                        await _Attr(xml, "state", "hidden").ConfigureAwait(false);
                    }
                    else if (sheet.Visibility == XlsxWorksheetVisibility.VeryHidden)
                    {
                        await _Attr(xml, "state", "veryHidden").ConfigureAwait(false);
                    }

                    await xml.WriteAttributeStringAsync("r", "id", _RelNs, $"rId{id}").ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                }

                await xml.WriteEndElementAsync().ConfigureAwait(false); // sheets

                if (workbook.DefinedNames.Count > 0)
                {
                    await _Start(xml, "definedNames", _SpreadsheetNs).ConfigureAwait(false);
                    foreach (var definedName in workbook.DefinedNames)
                    {
                        await _Start(xml, "definedName", _SpreadsheetNs).ConfigureAwait(false);
                        await _Attr(xml, "name", XlsxTabularWriter.EncodeXstring(definedName.Name.Trim()))
                            .ConfigureAwait(false);

                        if (definedName.LocalSheetId is { } localSheetId)
                        {
                            await _Attr(xml, "localSheetId", localSheetId.ToString(CultureInfo.InvariantCulture))
                                .ConfigureAwait(false);
                        }

                        if (definedName.Hidden)
                        {
                            await _Attr(xml, "hidden", "1").ConfigureAwait(false);
                        }

                        var formula = _ValidateFormula(
                            definedName.Formula,
                            $"DefinedName '{definedName.Name}' formula"
                        );
                        await xml.WriteStringAsync(formula).ConfigureAwait(false);
                        await xml.WriteEndElementAsync().ConfigureAwait(false);
                    }

                    await xml.WriteEndElementAsync().ConfigureAwait(false); // definedNames
                }

                await xml.WriteEndElementAsync().ConfigureAwait(false); // workbook
                await xml.WriteEndDocumentAsync().ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private static async ValueTask _WriteWorksheetAsync(
        ZipArchive archive,
        string entryPath,
        XlsxWorksheetDefinition sheet,
        bool isTabSelected,
        StyleRegistry styles,
        CancellationToken cancellationToken
    )
    {
        var effectiveColumnWidths = _ComputeColumnWidths(sheet);

        var entry = XlsxArchive.CreateEntry(archive, entryPath);
        await using var stream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var xml = _CreateXmlWriter(stream);

        await xml.WriteStartDocumentAsync().ConfigureAwait(false);
        await _Start(xml, "worksheet", _SpreadsheetNs).ConfigureAwait(false);

        // 1. sheetViews
        await _WriteSheetViewsAsync(xml, sheet, isTabSelected).ConfigureAwait(false);

        // 2. cols
        await _WriteColumnsAsync(xml, sheet, effectiveColumnWidths).ConfigureAwait(false);

        // 3. sheetData
        await _Start(xml, "sheetData", _SpreadsheetNs).ConfigureAwait(false);

        var rowNumber = 1;
        if (sheet.Rows is not null)
        {
            foreach (var row in sheet.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await _WriteRowAsync(xml, row, rowNumber, sheet, effectiveColumnWidths, styles).ConfigureAwait(false);
                rowNumber++;
            }
        }
        else if (sheet.AsyncRows is not null)
        {
            await foreach (var row in sheet.AsyncRows.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (rowNumber > XlsxTabularWriter.MaxExcelRows)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(sheet),
                        $"Worksheet '{sheet.Name}' exceeds Excel's maximum of {XlsxTabularWriter.MaxExcelRows.ToString(CultureInfo.InvariantCulture)} rows."
                    );
                }

                _ValidateRow(row, rowNumber, sheet.Name, styles);
                await _WriteRowAsync(xml, row, rowNumber, sheet, effectiveColumnWidths, styles).ConfigureAwait(false);
                rowNumber++;
            }
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false); // sheetData

        // 4. mergeCells (strictly after sheetData)
        await _WriteMergedCellsAsync(xml, sheet.MergedCells).ConfigureAwait(false);

        // 5. dataValidations (strictly after mergeCells)
        if (sheet.DataValidations.Count > 0)
        {
            await _WriteDataValidationsAsync(xml, sheet.DataValidations).ConfigureAwait(false);
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false); // worksheet
        await xml.WriteEndDocumentAsync().ConfigureAwait(false);
        await xml.FlushAsync().ConfigureAwait(false);
    }

    private static async ValueTask _WriteSheetViewsAsync(
        XmlWriter xml,
        XlsxWorksheetDefinition sheet,
        bool isTabSelected
    )
    {
        await _Start(xml, "sheetViews", _SpreadsheetNs).ConfigureAwait(false);
        await _Start(xml, "sheetView", _SpreadsheetNs).ConfigureAwait(false);

        if (isTabSelected)
        {
            await _Attr(xml, "tabSelected", "1").ConfigureAwait(false);
        }

        if (sheet.RightToLeft)
        {
            await _Attr(xml, "rightToLeft", "1").ConfigureAwait(false);
        }

        await _Attr(xml, "workbookViewId", "0").ConfigureAwait(false);

        if (sheet.FreezeRows > 0 || sheet.FreezeColumns > 0)
        {
            await _Start(xml, "pane", _SpreadsheetNs).ConfigureAwait(false);

            if (sheet.FreezeColumns > 0)
            {
                await _Attr(xml, "xSplit", sheet.FreezeColumns.ToString(CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
            }

            if (sheet.FreezeRows > 0)
            {
                await _Attr(xml, "ySplit", sheet.FreezeRows.ToString(CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);
            }

            var topLeftCell = XlsxTabularWriter.CellRef(sheet.FreezeColumns, sheet.FreezeRows + 1);
            await _Attr(xml, "topLeftCell", topLeftCell).ConfigureAwait(false);

            var activePane =
                sheet.FreezeRows > 0 && sheet.FreezeColumns > 0 ? "bottomRight"
                : sheet.FreezeRows > 0 ? "bottomLeft"
                : "topRight";
            await _Attr(xml, "activePane", activePane).ConfigureAwait(false);
            await _Attr(xml, "state", "frozen").ConfigureAwait(false);
            await xml.WriteEndElementAsync().ConfigureAwait(false); // pane
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false); // sheetView
        await xml.WriteEndElementAsync().ConfigureAwait(false); // sheetViews
    }

    private static async ValueTask _WriteColumnsAsync(
        XmlWriter xml,
        XlsxWorksheetDefinition sheet,
        double?[] effectiveWidths
    )
    {
        var hasAnyCol = false;
        var colCount = Math.Max(sheet.Columns.Count, effectiveWidths.Length);

        for (var i = 0; i < colCount; i++)
        {
            var isHidden = i < sheet.Columns.Count && sheet.Columns[i].Hidden;
            var width = i < effectiveWidths.Length ? effectiveWidths[i] : null;
            if (isHidden || width is not null)
            {
                hasAnyCol = true;
                break;
            }
        }

        if (!hasAnyCol)
        {
            return;
        }

        await _Start(xml, "cols", _SpreadsheetNs).ConfigureAwait(false);

        for (var i = 0; i < colCount; i++)
        {
            var isHidden = i < sheet.Columns.Count && sheet.Columns[i].Hidden;
            var width = i < effectiveWidths.Length ? effectiveWidths[i] : null;
            if (!isHidden && width is null)
            {
                continue;
            }

            var colNumber = (i + 1).ToString(CultureInfo.InvariantCulture);
            await _Start(xml, "col", _SpreadsheetNs).ConfigureAwait(false);
            await _Attr(xml, "min", colNumber).ConfigureAwait(false);
            await _Attr(xml, "max", colNumber).ConfigureAwait(false);
            await _Attr(xml, "width", (width ?? 10.0).ToString("0.##", CultureInfo.InvariantCulture))
                .ConfigureAwait(false);
            await _Attr(xml, "customWidth", "1").ConfigureAwait(false);
            if (isHidden)
            {
                await _Attr(xml, "hidden", "1").ConfigureAwait(false);
            }

            await xml.WriteEndElementAsync().ConfigureAwait(false);
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false); // cols
    }

    private static async ValueTask _WriteRowAsync(
        XmlWriter xml,
        XlsxRowDefinition row,
        int rowIndex,
        XlsxWorksheetDefinition sheet,
        double?[] effectiveColumnWidths,
        StyleRegistry styles
    )
    {
        var effectiveHeight = row.Height;
        if (effectiveHeight is null && sheet.AutoEstimateWrappedRowHeights)
        {
            effectiveHeight = _EstimateWrappedRowHeight(row, effectiveColumnWidths);
        }

        await _Start(xml, "row", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", rowIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);

        if (effectiveHeight is { } ht)
        {
            await _Attr(xml, "ht", ht.ToString("0.##", CultureInfo.InvariantCulture)).ConfigureAwait(false);
            await _Attr(xml, "customHeight", "1").ConfigureAwait(false);
        }

        if (row.Hidden)
        {
            await _Attr(xml, "hidden", "1").ConfigureAwait(false);
        }

        var cells = row.Cells;
        for (var colIndex = 0; colIndex < cells.Count; colIndex++)
        {
            var cellDef = cells[colIndex];
            var colDef = colIndex < sheet.Columns.Count ? sheet.Columns[colIndex] : null;
            var baseStyle = cellDef.Style ?? row.RowStyle;
            var numberFormat = XlsxTabularWriter.SanitizeOrNull(cellDef.NumberFormat)
                ?? XlsxTabularWriter.SanitizeOrNull(baseStyle?.NumberFormat)
                ?? XlsxTabularWriter.SanitizeOrNull(colDef?.NumberFormat);

            var effectiveKind = _IsPre1900Date(cellDef.Value) ? TabularCellKind.Text : cellDef.Value.Kind;
            var styleIndex = styles.GetStyleIndex(baseStyle, numberFormat, effectiveKind);

            await _WriteCellAsync(xml, colIndex, rowIndex, cellDef.Value, styleIndex).ConfigureAwait(false);
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false); // row
    }

    private static async ValueTask _WriteCellAsync(
        XmlWriter xml,
        int colIndex,
        int rowIndex,
        TabularCellValue value,
        int styleIndex
    )
    {
        switch (value.Kind)
        {
            case TabularCellKind.Null:
                if (styleIndex != 0)
                {
                    await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "r", XlsxTabularWriter.CellRef(colIndex, rowIndex)).ConfigureAwait(false);
                    await _Attr(xml, "s", styleIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                }

                break;

            case TabularCellKind.Text:
                await _WriteInlineStringCellAsync(xml, colIndex, rowIndex, value.TextValue ?? string.Empty, styleIndex)
                    .ConfigureAwait(false);
                break;

            case TabularCellKind.Integer:
                await _WriteNumericCellAsync(
                        xml,
                        colIndex,
                        rowIndex,
                        value.IntegerValue.ToString(CultureInfo.InvariantCulture),
                        styleIndex
                    )
                    .ConfigureAwait(false);
                break;

            case TabularCellKind.Decimal:
                await _WriteNumericCellAsync(
                        xml,
                        colIndex,
                        rowIndex,
                        value.DecimalValue.ToString(CultureInfo.InvariantCulture),
                        styleIndex
                    )
                    .ConfigureAwait(false);
                break;

            case TabularCellKind.Double:
                if (double.IsNaN(value.DoubleValue) || double.IsInfinity(value.DoubleValue))
                {
                    await _WriteInlineStringCellAsync(
                            xml,
                            colIndex,
                            rowIndex,
                            value.DoubleValue.ToString(CultureInfo.InvariantCulture),
                            styleIndex
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    await _WriteNumericCellAsync(
                            xml,
                            colIndex,
                            rowIndex,
                            value.DoubleValue.ToString("G", CultureInfo.InvariantCulture),
                            styleIndex
                        )
                        .ConfigureAwait(false);
                }

                break;

            case TabularCellKind.Boolean:
                await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "r", XlsxTabularWriter.CellRef(colIndex, rowIndex)).ConfigureAwait(false);
                if (styleIndex != 0)
                {
                    await _Attr(xml, "s", styleIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                }

                await _Attr(xml, "t", "b").ConfigureAwait(false);
                await _Start(xml, "v", _SpreadsheetNs).ConfigureAwait(false);
                await xml.WriteStringAsync(value.BooleanValue ? "1" : "0").ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
                break;

            case TabularCellKind.DateOnly:
            {
                if (
                    XlsxTabularWriter.TryToExcelSerialDate(
                        value.DateOnlyValue.ToDateTime(TimeOnly.MinValue),
                        out var serial
                    )
                )
                {
                    await _WriteNumericCellAsync(
                            xml,
                            colIndex,
                            rowIndex,
                            serial.ToString("G17", CultureInfo.InvariantCulture),
                            styleIndex
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    await _WriteInlineStringCellAsync(
                            xml,
                            colIndex,
                            rowIndex,
                            value.DateOnlyValue.ToString("O", CultureInfo.InvariantCulture),
                            styleIndex
                        )
                        .ConfigureAwait(false);
                }

                break;
            }

            case TabularCellKind.DateTime:
            {
                if (XlsxTabularWriter.TryToExcelSerialDate(value.DateTimeValue, out var serial))
                {
                    await _WriteNumericCellAsync(
                            xml,
                            colIndex,
                            rowIndex,
                            serial.ToString("G17", CultureInfo.InvariantCulture),
                            styleIndex
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    await _WriteInlineStringCellAsync(
                            xml,
                            colIndex,
                            rowIndex,
                            value.DateTimeValue.ToString("O", CultureInfo.InvariantCulture),
                            styleIndex
                        )
                        .ConfigureAwait(false);
                }

                break;
            }

            case TabularCellKind.DateTimeOffset:
            {
                if (XlsxTabularWriter.TryToExcelSerialDate(value.DateTimeOffsetValue.UtcDateTime, out var serial))
                {
                    await _WriteNumericCellAsync(
                            xml,
                            colIndex,
                            rowIndex,
                            serial.ToString("G17", CultureInfo.InvariantCulture),
                            styleIndex
                        )
                        .ConfigureAwait(false);
                }
                else
                {
                    await _WriteInlineStringCellAsync(
                            xml,
                            colIndex,
                            rowIndex,
                            value.DateTimeOffsetValue.ToString("O", CultureInfo.InvariantCulture),
                            styleIndex
                        )
                        .ConfigureAwait(false);
                }

                break;
            }

            case TabularCellKind.Formula:
                await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "r", XlsxTabularWriter.CellRef(colIndex, rowIndex)).ConfigureAwait(false);
                if (styleIndex != 0)
                {
                    await _Attr(xml, "s", styleIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                }

                await _Start(xml, "f", _SpreadsheetNs).ConfigureAwait(false);
                await xml.WriteStringAsync(XlsxTabularWriter.SanitizeXmlString(value.FormulaValue!))
                    .ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
                break;
        }
    }

    private static async ValueTask _WriteInlineStringCellAsync(
        XmlWriter xml,
        int colIndex,
        int rowIndex,
        string text,
        int styleIndex
    )
    {
        var sanitized = XlsxTabularWriter.EncodeXstring(text);

        await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", XlsxTabularWriter.CellRef(colIndex, rowIndex)).ConfigureAwait(false);
        if (styleIndex != 0)
        {
            await _Attr(xml, "s", styleIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        await _Attr(xml, "t", "inlineStr").ConfigureAwait(false);
        await _Start(xml, "is", _SpreadsheetNs).ConfigureAwait(false);
        await _Start(xml, "t", _SpreadsheetNs).ConfigureAwait(false);

        if (sanitized.Length > 0 && (char.IsWhiteSpace(sanitized[0]) || char.IsWhiteSpace(sanitized[^1])))
        {
            await xml.WriteAttributeStringAsync("xml", "space", ns: null, "preserve").ConfigureAwait(false);
        }

        await xml.WriteStringAsync(sanitized).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async ValueTask _WriteNumericCellAsync(
        XmlWriter xml,
        int colIndex,
        int rowIndex,
        string invariantValue,
        int styleIndex
    )
    {
        await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", XlsxTabularWriter.CellRef(colIndex, rowIndex)).ConfigureAwait(false);
        if (styleIndex != 0)
        {
            await _Attr(xml, "s", styleIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        await _Start(xml, "v", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteStringAsync(invariantValue).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async ValueTask _WriteMergedCellsAsync(XmlWriter xml, IReadOnlyList<XlsxMergedRange> mergedCells)
    {
        // A merge joins at least two cells. A range of one, such as a banner over a sheet with a single column, already
        // looks as asked, so it is left out instead of refused.
        var ranges = mergedCells
            .Where(static range => range.StartRow != range.EndRow || range.StartColumn != range.EndColumn)
            .ToList();
        if (ranges.Count == 0)
        {
            return;
        }

        await _Start(xml, "mergeCells", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "count", ranges.Count.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);

        foreach (var range in ranges)
        {
            var refStr = _RangeRef(range.StartRow, range.StartColumn, range.EndRow, range.EndColumn);
            await _Start(xml, "mergeCell", _SpreadsheetNs).ConfigureAwait(false);
            await _Attr(xml, "ref", refStr).ConfigureAwait(false);
            await xml.WriteEndElementAsync().ConfigureAwait(false);
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async ValueTask _WriteDataValidationsAsync(
        XmlWriter xml,
        IReadOnlyList<XlsxDataValidation> validations
    )
    {
        await _Start(xml, "dataValidations", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "count", validations.Count.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);

        foreach (var validation in validations)
        {
            await _Start(xml, "dataValidation", _SpreadsheetNs).ConfigureAwait(false);
            await _Attr(xml, "type", "list").ConfigureAwait(false);
            await _Attr(xml, "allowBlank", validation.AllowBlank ? "1" : "0").ConfigureAwait(false);

            if (!string.IsNullOrEmpty(validation.PromptTitle) || !string.IsNullOrEmpty(validation.PromptMessage))
            {
                await _Attr(xml, "showInputMessage", "1").ConfigureAwait(false);
            }

            if (validation.ShowErrorMessage)
            {
                await _Attr(xml, "showErrorMessage", "1").ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(validation.ErrorTitle))
            {
                await _Attr(xml, "errorTitle", XlsxTabularWriter.EncodeXstring(validation.ErrorTitle))
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(validation.ErrorMessage))
            {
                await _Attr(xml, "error", XlsxTabularWriter.EncodeXstring(validation.ErrorMessage))
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(validation.PromptTitle))
            {
                await _Attr(xml, "promptTitle", XlsxTabularWriter.EncodeXstring(validation.PromptTitle))
                    .ConfigureAwait(false);
            }

            if (!string.IsNullOrEmpty(validation.PromptMessage))
            {
                await _Attr(xml, "prompt", XlsxTabularWriter.EncodeXstring(validation.PromptMessage))
                    .ConfigureAwait(false);
            }

            await _Attr(xml, "sqref", _NormalizeSqref(validation.Sqref)).ConfigureAwait(false);

            await _Start(xml, "formula1", _SpreadsheetNs).ConfigureAwait(false);
            await xml.WriteStringAsync(_ValidateFormula(validation.Formula1, "Data validation Formula1"))
                .ConfigureAwait(false);
            await xml.WriteEndElementAsync().ConfigureAwait(false); // formula1

            await xml.WriteEndElementAsync().ConfigureAwait(false); // dataValidation
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static ValueTask _WriteStylesXmlAsync(
        ZipArchive archive,
        StyleRegistry styles,
        CancellationToken cancellationToken
    )
    {
        return _WriteEntryAsync(
            archive,
            "xl/styles.xml",
            async xml =>
            {
                await xml.WriteStartDocumentAsync().ConfigureAwait(false);
                await _Start(xml, "styleSheet", _SpreadsheetNs).ConfigureAwait(false);

                // 1. numFmts
                if (styles.CustomNumFmts.Count > 0)
                {
                    await _Start(xml, "numFmts", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "count", styles.CustomNumFmts.Count.ToString(CultureInfo.InvariantCulture))
                        .ConfigureAwait(false);

                    foreach (var (id, code) in styles.CustomNumFmts)
                    {
                        await _Start(xml, "numFmt", _SpreadsheetNs).ConfigureAwait(false);
                        await _Attr(xml, "numFmtId", id.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                        await _Attr(xml, "formatCode", XlsxTabularWriter.EncodeXstring(code)).ConfigureAwait(false);
                        await xml.WriteEndElementAsync().ConfigureAwait(false);
                    }

                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                }

                // 2. fonts
                await _Start(xml, "fonts", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "count", styles.Fonts.Count.ToString(CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);

                foreach (var font in styles.Fonts)
                {
                    await _Start(xml, "font", _SpreadsheetNs).ConfigureAwait(false);
                    if (font.Bold)
                    {
                        await _Start(xml, "b", _SpreadsheetNs).ConfigureAwait(false);
                        await xml.WriteEndElementAsync().ConfigureAwait(false);
                    }

                    if (font.Italic)
                    {
                        await _Start(xml, "i", _SpreadsheetNs).ConfigureAwait(false);
                        await xml.WriteEndElementAsync().ConfigureAwait(false);
                    }

                    await _Start(xml, "sz", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "val", font.Size.ToString("0.##", CultureInfo.InvariantCulture))
                        .ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);

                    if (font.ColorArgb is not null)
                    {
                        await _Start(xml, "color", _SpreadsheetNs).ConfigureAwait(false);
                        await _Attr(xml, "rgb", font.ColorArgb).ConfigureAwait(false);
                        await xml.WriteEndElementAsync().ConfigureAwait(false);
                    }

                    await _Start(xml, "name", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "val", XlsxTabularWriter.EncodeXstring(font.Name)).ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);

                    await xml.WriteEndElementAsync().ConfigureAwait(false); // font
                }

                await xml.WriteEndElementAsync().ConfigureAwait(false); // fonts

                // 3. fills (index 0 = none, index 1 = gray125 required by Excel, 2+ = solid)
                await _Start(xml, "fills", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "count", styles.Fills.Count.ToString(CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);

                foreach (var fill in styles.Fills)
                {
                    await _Start(xml, "fill", _SpreadsheetNs).ConfigureAwait(false);
                    await _Start(xml, "patternFill", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "patternType", fill.PatternType).ConfigureAwait(false);

                    if (fill.ColorArgb is not null)
                    {
                        await _Start(xml, "fgColor", _SpreadsheetNs).ConfigureAwait(false);
                        await _Attr(xml, "rgb", fill.ColorArgb).ConfigureAwait(false);
                        await xml.WriteEndElementAsync().ConfigureAwait(false);

                        await _Start(xml, "bgColor", _SpreadsheetNs).ConfigureAwait(false);
                        await _Attr(xml, "indexed", "64").ConfigureAwait(false);
                        await xml.WriteEndElementAsync().ConfigureAwait(false);
                    }

                    await xml.WriteEndElementAsync().ConfigureAwait(false); // patternFill
                    await xml.WriteEndElementAsync().ConfigureAwait(false); // fill
                }

                await xml.WriteEndElementAsync().ConfigureAwait(false); // fills

                // 4. borders
                await _Start(xml, "borders", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "count", styles.Borders.Count.ToString(CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);

                foreach (var border in styles.Borders)
                {
                    await _Start(xml, "border", _SpreadsheetNs).ConfigureAwait(false);
                    await _WriteBorderEdgeAsync(xml, "left", border).ConfigureAwait(false);
                    await _WriteBorderEdgeAsync(xml, "right", border).ConfigureAwait(false);
                    await _WriteBorderEdgeAsync(xml, "top", border).ConfigureAwait(false);
                    await _WriteBorderEdgeAsync(xml, "bottom", border).ConfigureAwait(false);
                    await _Start(xml, "diagonal", _SpreadsheetNs).ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false); // border
                }

                await xml.WriteEndElementAsync().ConfigureAwait(false); // borders

                // 5. cellStyleXfs
                await _Start(xml, "cellStyleXfs", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "count", "1").ConfigureAwait(false);
                await _Start(xml, "xf", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "numFmtId", "0").ConfigureAwait(false);
                await _Attr(xml, "fontId", "0").ConfigureAwait(false);
                await _Attr(xml, "fillId", "0").ConfigureAwait(false);
                await _Attr(xml, "borderId", "0").ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);

                // 6. cellXfs
                await _Start(xml, "cellXfs", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "count", styles.CellXfs.Count.ToString(CultureInfo.InvariantCulture))
                    .ConfigureAwait(false);

                foreach (var xf in styles.CellXfs)
                {
                    await _Start(xml, "xf", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "numFmtId", xf.NumFmtId.ToString(CultureInfo.InvariantCulture))
                        .ConfigureAwait(false);
                    await _Attr(xml, "fontId", xf.FontId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                    await _Attr(xml, "fillId", xf.FillId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                    await _Attr(xml, "borderId", xf.BorderId.ToString(CultureInfo.InvariantCulture))
                        .ConfigureAwait(false);
                    await _Attr(xml, "xfId", "0").ConfigureAwait(false);

                    if (xf.NumFmtId != 0)
                    {
                        await _Attr(xml, "applyNumberFormat", "1").ConfigureAwait(false);
                    }

                    if (xf.FontId != 0)
                    {
                        await _Attr(xml, "applyFont", "1").ConfigureAwait(false);
                    }

                    if (xf.FillId != 0)
                    {
                        await _Attr(xml, "applyFill", "1").ConfigureAwait(false);
                    }

                    if (xf.BorderId != 0)
                    {
                        await _Attr(xml, "applyBorder", "1").ConfigureAwait(false);
                    }

                    var hasAlignment =
                        xf.WrapText
                        || xf.Horizontal != XlsxHorizontalAlignment.General
                        || xf.Vertical != XlsxVerticalAlignment.Bottom;

                    if (hasAlignment)
                    {
                        await _Attr(xml, "applyAlignment", "1").ConfigureAwait(false);
                        await _Start(xml, "alignment", _SpreadsheetNs).ConfigureAwait(false);

                        if (xf.Horizontal != XlsxHorizontalAlignment.General)
                        {
                            var h = xf.Horizontal switch
                            {
                                XlsxHorizontalAlignment.Left => "left",
                                XlsxHorizontalAlignment.Center => "center",
                                XlsxHorizontalAlignment.Right => "right",
                                _ => "general",
                            };
                            await _Attr(xml, "horizontal", h).ConfigureAwait(false);
                        }

                        if (xf.Vertical != XlsxVerticalAlignment.Bottom)
                        {
                            var v = xf.Vertical switch
                            {
                                XlsxVerticalAlignment.Center => "center",
                                XlsxVerticalAlignment.Top => "top",
                                _ => "bottom",
                            };
                            await _Attr(xml, "vertical", v).ConfigureAwait(false);
                        }

                        if (xf.WrapText)
                        {
                            await _Attr(xml, "wrapText", "1").ConfigureAwait(false);
                        }

                        await xml.WriteEndElementAsync().ConfigureAwait(false); // alignment
                    }

                    await xml.WriteEndElementAsync().ConfigureAwait(false); // xf
                }

                await xml.WriteEndElementAsync().ConfigureAwait(false); // cellXfs
                await xml.WriteEndElementAsync().ConfigureAwait(false); // styleSheet
                await xml.WriteEndDocumentAsync().ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    private static async Task _WriteBorderEdgeAsync(XmlWriter xml, string edgeName, BorderKey border)
    {
        await _Start(xml, edgeName, _SpreadsheetNs).ConfigureAwait(false);
        if (border.Thin)
        {
            await _Attr(xml, "style", "thin").ConfigureAwait(false);
            if (border.ColorArgb is not null)
            {
                await _Start(xml, "color", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "rgb", border.ColorArgb).ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
            }
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static double?[] _ComputeColumnWidths(XlsxWorksheetDefinition sheet)
    {
        var maxCols = sheet.Columns.Count;
        if (sheet.AutoFitColumns && sheet.Rows is not null)
        {
            for (var r = 0; r < sheet.Rows.Count; r++)
            {
                maxCols = Math.Max(maxCols, sheet.Rows[r].Cells.Count);
            }
        }

        if (maxCols == 0)
        {
            return [];
        }

        var widths = new double?[maxCols];

        // Start with explicit widths.
        for (var i = 0; i < sheet.Columns.Count; i++)
        {
            if (sheet.Columns[i].Width is { } explicitWidth)
            {
                widths[i] = explicitWidth;
            }
        }

        if (!sheet.AutoFitColumns || sheet.Rows is null)
        {
            return widths;
        }

        // Track multi-column merged ranges intersecting actual rows without materializing a per-cell set.
        List<XlsxMergedRange>? multiColMerges = null;
        if (sheet.MergedCells.Count > 0 && sheet.Rows.Count > 0)
        {
            foreach (var merge in sheet.MergedCells)
            {
                if (
                    merge.EndColumn > merge.StartColumn
                    && merge.StartRow <= sheet.Rows.Count
                    && merge.StartColumn <= maxCols
                )
                {
                    multiColMerges ??= [];
                    multiColMerges.Add(merge);
                }
            }

            multiColMerges?.Sort(static (a, b) => a.StartRow.CompareTo(b.StartRow));
        }

        List<XlsxMergedRange>? activeMerges = multiColMerges is not null ? [] : null;
        var nextMergeIndex = 0;

        var measured = new double[maxCols];
        for (var r = 0; r < sheet.Rows.Count; r++)
        {
            var excelRow = r + 1;
            if (multiColMerges is not null && activeMerges is not null)
            {
                while (nextMergeIndex < multiColMerges.Count && multiColMerges[nextMergeIndex].StartRow <= excelRow)
                {
                    activeMerges.Add(multiColMerges[nextMergeIndex]);
                    nextMergeIndex++;
                }

                for (var i = activeMerges.Count - 1; i >= 0; i--)
                {
                    if (activeMerges[i].EndRow < excelRow)
                    {
                        activeMerges.RemoveAt(i);
                    }
                }
            }

            var row = sheet.Rows[r];
            for (var c = 0; c < row.Cells.Count; c++)
            {
                if (widths[c] is not null)
                {
                    continue;
                }

                if (activeMerges is { Count: > 0 } && _IsColumnInRanges(activeMerges, c + 1))
                {
                    continue;
                }

                var cell = row.Cells[c];
                var effectiveStyle = cell.Style ?? row.RowStyle;
                var text = _DisplayTextForWidth(cell.Value);
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                var maxLineWidth = MeasureMaxLineDisplayWidth(text);
                var boldFactor = effectiveStyle?.Bold == true ? 1.12 : 1.0;
                var candidate = (maxLineWidth * boldFactor) + 3.0;
                if (candidate > measured[c])
                {
                    measured[c] = candidate;
                }
            }
        }

        for (var c = 0; c < maxCols; c++)
        {
            if (widths[c] is not null)
            {
                continue;
            }

            if (measured[c] <= 0)
            {
                continue;
            }

            var minW = c < sheet.Columns.Count ? sheet.Columns[c].MinWidth : 8.0;
            var maxW = c < sheet.Columns.Count ? sheet.Columns[c].MaxWidth : 60.0;
            widths[c] = Math.Clamp(Math.Round(measured[c], 1, MidpointRounding.AwayFromZero), minW, maxW);
        }

        return widths;
    }

    private static double? _EstimateWrappedRowHeight(XlsxRowDefinition row, double?[] effectiveColumnWidths)
    {
        var maxLines = 1;
        var hasWrappedCell = false;

        for (var c = 0; c < row.Cells.Count; c++)
        {
            var cell = row.Cells[c];
            var style = cell.Style ?? row.RowStyle;
            if (style?.WrapText != true)
            {
                continue;
            }

            hasWrappedCell = true;
            var text = _DisplayTextForWidth(cell.Value);
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            var colWidth = c < effectiveColumnWidths.Length && effectiveColumnWidths[c] is { } w ? w : 20.0;
            var usableCols = Math.Max(4.0, colWidth - 2.0);
            var lines = 0;

            foreach (var segment in text.Split('\n'))
            {
                var displayLen = MeasureDisplayWidth(segment.AsSpan().TrimEnd('\r'));
                lines += Math.Max(1, (int)Math.Ceiling(displayLen / usableCols));
            }

            if (lines > maxLines)
            {
                maxLines = lines;
            }
        }

        if (!hasWrappedCell || maxLines <= 1)
        {
            return null;
        }

        return Math.Min(XlsxTabularWriter.MaxExcelRowHeight, (maxLines * 15.0) + 6.0);
    }

    private static string _DisplayTextForWidth(TabularCellValue value) =>
        value.Kind switch
        {
            TabularCellKind.Null => string.Empty,
            TabularCellKind.Text => value.TextValue ?? string.Empty,
            TabularCellKind.Integer => value.IntegerValue.ToString(CultureInfo.InvariantCulture),
            TabularCellKind.Decimal => value.DecimalValue.ToString("0.00", CultureInfo.InvariantCulture),
            TabularCellKind.Double => value.DoubleValue.ToString("G6", CultureInfo.InvariantCulture),
            TabularCellKind.Boolean => value.BooleanValue ? "TRUE" : "FALSE",
            TabularCellKind.DateOnly => "yyyy-mm-dd",
            TabularCellKind.DateTime => "yyyy-mm-dd hh:mm:ss",
            TabularCellKind.DateTimeOffset => "yyyy-mm-dd hh:mm:ss",
            TabularCellKind.Formula => "00000000.00",
            _ => string.Empty,
        };

    /// <summary>
    /// Measures the widest line in <paramref name="text" />, ignoring Unicode combining marks (such as Arabic harakat)
    /// and invisible format characters so auto-fitted widths are not inflated by diacritics.
    /// </summary>
    internal static double MeasureMaxLineDisplayWidth(string text)
    {
        double max = 0;
        var span = text.AsSpan();

        while (!span.IsEmpty)
        {
            var nl = span.IndexOf('\n');
            ReadOnlySpan<char> line;
            if (nl >= 0)
            {
                line = span[..nl].TrimEnd('\r');
                span = span[(nl + 1)..];
            }
            else
            {
                line = span.TrimEnd('\r');
                span = [];
            }

            var w = MeasureDisplayWidth(line);
            if (w > max)
            {
                max = w;
            }
        }

        return max;
    }

    internal static double MeasureDisplayWidth(ReadOnlySpan<char> text)
    {
        double width = 0;
        var i = 0;
        while (i < text.Length)
        {
            var status = Rune.DecodeFromUtf16(text[i..], out var rune, out var charsConsumed);
            if (status != OperationStatus.Done || charsConsumed <= 0)
            {
                i++;
                continue;
            }

            i += charsConsumed;
            var category = Rune.GetUnicodeCategory(rune);

            // Ignore combining marks (Arabic harakat, accents, tatweel/joiners/bidi controls).
            if (
                category
                is UnicodeCategory.NonSpacingMark
                    or UnicodeCategory.EnclosingMark
                    or UnicodeCategory.Format
                    or UnicodeCategory.Control
            )
            {
                continue;
            }

            // CJK / fullwidth characters occupy roughly 2 Latin character cells.
            width += _IsWideRune(rune) ? 2.0 : 1.0;
        }

        return width;
    }

    private static bool _IsWideRune(Rune rune)
    {
        var v = rune.Value;
        return v
            is (>= 0x1100 and <= 0x115F)
                or (>= 0x2E80 and <= 0xA4CF)
                or (>= 0xAC00 and <= 0xD7A3)
                or (>= 0xF900 and <= 0xFAFF)
                or (>= 0xFE10 and <= 0xFE19)
                or (>= 0xFE30 and <= 0xFE6F)
                or (>= 0xFF00 and <= 0xFF60)
                or (>= 0xFFE0 and <= 0xFFE6);
    }

    private static bool _IsPre1900Date(TabularCellValue value) =>
        value.Kind switch
        {
            TabularCellKind.DateOnly => !XlsxTabularWriter.TryToExcelSerialDate(
                value.DateOnlyValue.ToDateTime(TimeOnly.MinValue),
                out _
            ),
            TabularCellKind.DateTime => !XlsxTabularWriter.TryToExcelSerialDate(value.DateTimeValue, out _),
            TabularCellKind.DateTimeOffset => !XlsxTabularWriter.TryToExcelSerialDate(
                value.DateTimeOffsetValue.UtcDateTime,
                out _
            ),
            _ => false,
        };

    private static bool _IsColumnInRanges(List<XlsxMergedRange> ranges, int oneBasedCol)
    {
        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            if (oneBasedCol >= range.StartColumn && oneBasedCol <= range.EndColumn)
            {
                return true;
            }
        }

        return false;
    }

    private static string _StripLeadingEquals(string formula)
    {
        var trimmed = formula.Trim();
        return trimmed.StartsWith('=', StringComparison.Ordinal) ? trimmed[1..].TrimStart() : trimmed;
    }

    private static string? _NormalizeArgb(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }

        var trimmed = hex.Trim();
        if (trimmed.StartsWith('#', StringComparison.Ordinal))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length == 6)
        {
            trimmed = "FF" + trimmed;
        }

        if (trimmed.Length != 8)
        {
            throw new ArgumentException($"Color '{hex}' must be 6-digit RGB or 8-digit ARGB hexadecimal.", nameof(hex));
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i]))
            {
                throw new ArgumentException(
                    $"Color '{hex}' must be 6-digit RGB or 8-digit ARGB hexadecimal.",
                    nameof(hex)
                );
            }
        }

        return trimmed.ToUpperInvariant();
    }

    private readonly record struct FontKey(bool Bold, bool Italic, double Size, string Name, string? ColorArgb);

    private readonly record struct FillKey(string PatternType, string? ColorArgb);

    private readonly record struct BorderKey(bool Thin, string? ColorArgb);

    private readonly record struct CellXfKey(
        int NumFmtId,
        int FontId,
        int FillId,
        int BorderId,
        bool WrapText,
        XlsxHorizontalAlignment Horizontal,
        XlsxVerticalAlignment Vertical
    );

    private sealed class StyleRegistry
    {
        private readonly Dictionary<string, int> _numFmtLookup = [with(StringComparer.Ordinal)];
        private readonly Dictionary<FontKey, int> _fontLookup = [];
        private readonly Dictionary<FillKey, int> _fillLookup = [];
        private readonly Dictionary<BorderKey, int> _borderLookup = [];
        private readonly Dictionary<CellXfKey, int> _xfLookup = [];
        private readonly HashSet<XlsxCellStyle> _validStyles = [];

        private int _nextNumFmtId = _FirstCustomNumFmtId;

        public StyleRegistry()
        {
            // Default font 0
            var defaultFont = new FontKey(Bold: false, Italic: false, 11.0, "Calibri", ColorArgb: null);
            Fonts.Add(defaultFont);
            _fontLookup[defaultFont] = 0;

            // Required fills 0 (none) and 1 (gray125)
            var fillNone = new FillKey("none", ColorArgb: null);
            var fillGray = new FillKey("gray125", ColorArgb: null);
            Fills.Add(fillNone);
            Fills.Add(fillGray);
            _fillLookup[fillNone] = 0;
            _fillLookup[fillGray] = 1;

            // Default border 0 (none)
            var defaultBorder = new BorderKey(Thin: false, ColorArgb: null);
            Borders.Add(defaultBorder);
            _borderLookup[defaultBorder] = 0;

            // Default cellXf 0 (General)
            var defaultXf = new CellXfKey(
                0,
                0,
                0,
                0,
                WrapText: false,
                XlsxHorizontalAlignment.General,
                XlsxVerticalAlignment.Bottom
            );
            CellXfs.Add(defaultXf);
            _xfLookup[defaultXf] = 0;
        }

        public List<(int Id, string Code)> CustomNumFmts { get; } = [];
        public List<FontKey> Fonts { get; } = [];
        public List<FillKey> Fills { get; } = [];
        public List<BorderKey> Borders { get; } = [];
        public List<CellXfKey> CellXfs { get; } = [];

        /// <summary>Refuses a style Excel cannot read. Each distinct style is checked once, however many cells share it.</summary>
        public void EnsureValid(XlsxCellStyle? style)
        {
            if (style is null || !_validStyles.Add(style))
            {
                return;
            }

            XlsxTabularWriter.EnsureSize(
                style.FontSize,
                XlsxTabularWriter.MinExcelFontSize,
                XlsxTabularWriter.MaxExcelFontSize,
                "Font size must be from 1 to 409 points.",
                nameof(style)
            );
            _ = _NormalizeArgb(style.FontColorHex);
            _ = _NormalizeArgb(style.FillColorHex);
            if (style.ThinBorder)
            {
                _ = _NormalizeArgb(style.BorderColorHex);
            }
        }

        public int GetStyleIndex(XlsxCellStyle? style, string? explicitNumberFormat, TabularCellKind cellKind)
        {
            var effectiveFormat = explicitNumberFormat
                ?? cellKind switch
                {
                    TabularCellKind.DateOnly => "yyyy-mm-dd",
                    TabularCellKind.DateTime or TabularCellKind.DateTimeOffset => "yyyy-mm-dd hh:mm:ss",
                    TabularCellKind.Decimal => "0.00",
                    TabularCellKind.Integer => "0",
                    _ => null,
                };

            var numFmtId = effectiveFormat is null ? 0 : _RegisterNumFmt(effectiveFormat);

            var fontId = 0;
            var fillId = 0;
            var borderId = 0;
            var wrap = false;
            var horizontal = XlsxHorizontalAlignment.General;
            var vertical = XlsxVerticalAlignment.Bottom;

            if (style is not null)
            {
                var fontKey = new FontKey(
                    style.Bold,
                    style.Italic,
                    style.FontSize ?? 11.0,
                    XlsxTabularWriter.SanitizeOrNull(style.FontName)?.Trim() ?? "Calibri",
                    _NormalizeArgb(style.FontColorHex)
                );
                fontId = _RegisterFont(fontKey);

                var fillColor = _NormalizeArgb(style.FillColorHex);
                if (fillColor is not null)
                {
                    fillId = _RegisterFill(new FillKey("solid", fillColor));
                }

                if (style.ThinBorder)
                {
                    var borderColor = _NormalizeArgb(style.BorderColorHex) ?? "FFD9D9D9";
                    borderId = _RegisterBorder(new BorderKey(Thin: true, borderColor));
                }

                wrap = style.WrapText;
                horizontal = style.HorizontalAlignment;
                vertical = style.VerticalAlignment;
            }

            var xfKey = new CellXfKey(numFmtId, fontId, fillId, borderId, wrap, horizontal, vertical);
            if (_xfLookup.TryGetValue(xfKey, out var existing))
            {
                return existing;
            }

            var index = CellXfs.Count;
            CellXfs.Add(xfKey);
            _xfLookup[xfKey] = index;
            return index;
        }

        private int _RegisterNumFmt(string code)
        {
            if (_numFmtLookup.TryGetValue(code, out var existing))
            {
                return existing;
            }

            var id = _nextNumFmtId++;
            _numFmtLookup[code] = id;
            CustomNumFmts.Add((id, code));
            return id;
        }

        private int _RegisterFont(FontKey key)
        {
            if (_fontLookup.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var index = Fonts.Count;
            Fonts.Add(key);
            _fontLookup[key] = index;
            return index;
        }

        private int _RegisterFill(FillKey key)
        {
            if (_fillLookup.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var index = Fills.Count;
            Fills.Add(key);
            _fillLookup[key] = index;
            return index;
        }

        private int _RegisterBorder(BorderKey key)
        {
            if (_borderLookup.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var index = Borders.Count;
            Borders.Add(key);
            _borderLookup[key] = index;
            return index;
        }
    }
}
