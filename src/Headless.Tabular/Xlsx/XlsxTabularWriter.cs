// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Xml;
using Headless.Checks;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// Zero-dependency, constant-memory streaming <c>.xlsx</c> writer over BCL <see cref="ZipArchive" /> and
/// <see cref="XmlWriter" />.
/// </summary>
/// <remarks>
/// <para>
/// Writes text cells as inline strings (<c>t="inlineStr"</c>) so no shared-string table grows with row count, streams
/// straight into non-seekable HTTP response streams, strips XML 1.0 illegal control characters, supports native
/// right-to-left sheet views (<c>rightToLeft="1"</c>) and custom number formats, and never writes data into formula
/// elements (<c>&lt;f&gt;</c>) or prefixes a literal apostrophe.
/// </para>
/// </remarks>
internal static class XlsxTabularWriter
{
    private const string _SpreadsheetNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string _RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string _PackageRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string _ContentTypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";

    internal const int MaxExcelRows = 1_048_576;
    internal const int MaxExcelColumns = 16_384;

    // Sizes are written with two decimals, so a smaller width or height would reach the file as 0.
    internal const double MinExcelSize = 0.01;
    internal const double MaxExcelColumnWidth = 255;
    internal const double MaxExcelRowHeight = 409;
    internal const double MinExcelFontSize = 1;
    internal const double MaxExcelFontSize = 409;

    private const string _TooManyRowsMessage = "Worksheet exceeds Excel's maximum of 1,048,576 rows.";
    private const string _TooManyColumnsMessage = "Worksheet exceeds Excel's maximum of 16,384 columns.";

    private const int _StyleGeneral = 0;
    private const int _StyleHeaderBold = 1;
    private const int _StyleDate = 2;
    private const int _StyleDateTime = 3;
    private const int _StyleDecimal = 4;
    private const int _StyleInteger = 5;
    private const int _FirstCustomNumFmtId = 164;

    private static readonly DateTime _ExcelEpoch = new(1900, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
    private static readonly SearchValues<char> _InvalidSheetNameChars = SearchValues.Create(":\\/?*[]");
    private static readonly UTF8Encoding _Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async ValueTask WriteAsync(
        Stream destination,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions options,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(destination);
        Argument.IsNotNull(columns);
        Argument.IsNotNull(rows);
        Argument.IsNotNull(options);

        _ValidateColumns(columns);

        var sheetName = ValidateSheetName(options.Sheet.SheetName, nameof(options));
        var styleMap = _BuildStyleMap(columns, options.Sheet);

#pragma warning disable CA2000 // Disposed below, but only after a complete write: disposing writes the central directory, which would make a cut-off file look complete and could hide the first exception.
        var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true, _Utf8NoBom);
#pragma warning restore CA2000

        await _WriteStaticPartsAsync(archive, sheetName, styleMap, cancellationToken).ConfigureAwait(false);
        await _WriteWorksheetAsync(archive, columns, rows, options, styleMap, cancellationToken).ConfigureAwait(false);
        await archive.DisposeAsync().ConfigureAwait(false);
    }

    public static ValueTask WriteAsync(
        Stream destination,
        IReadOnlyList<TabularColumn> columns,
        IEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions options,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(columns);
        Argument.IsNotNull(rows);
        Argument.IsNotNull(options);

        // A count known up front refuses the export before the first byte is written.
        if (rows.TryGetNonEnumeratedCount(out var rowCount))
        {
            var headerRowCount = options.IncludeHeader && columns.Count > 0 ? 1 : 0;
            Argument.IsLessThanOrEqualTo(rowCount, MaxExcelRows - headerRowCount, _TooManyRowsMessage, nameof(rows));
        }

        return WriteAsync(destination, columns, rows.ToAsyncEnumerable(), options, cancellationToken);
    }

    private static async ValueTask _WriteWorksheetAsync(
        ZipArchive archive,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions options,
        StyleMap styleMap,
        CancellationToken cancellationToken
    )
    {
        var entry = XlsxArchive.CreateEntry(archive, "xl/worksheets/sheet1.xml");
        await using var stream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var xml = _CreateXmlWriter(stream);

        await _WriteWorksheetStartAsync(xml, columns, options, cancellationToken).ConfigureAwait(false);

        var excelRowIndex = 1;
        if (options.IncludeHeader && columns.Count > 0)
        {
            await _WriteHeaderRowAsync(xml, columns, excelRowIndex).ConfigureAwait(false);
            excelRowIndex++;
        }

        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Argument.IsLessThanOrEqualTo(excelRowIndex, MaxExcelRows, _TooManyRowsMessage, nameof(rows));

            await _WriteDataRowAsync(xml, row, columns, styleMap, excelRowIndex).ConfigureAwait(false);
            excelRowIndex++;
        }

        await _WriteWorksheetEndAsync(xml).ConfigureAwait(false);
        await xml.FlushAsync().ConfigureAwait(false);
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

    private static async ValueTask _WriteStaticPartsAsync(
        ZipArchive archive,
        string sheetName,
        StyleMap styleMap,
        CancellationToken cancellationToken
    )
    {
        await _WriteEntryAsync(
                archive,
                "[Content_Types].xml",
                static async xml =>
                {
                    await xml.WriteStartDocumentAsync().ConfigureAwait(false);
                    await _Start(xml, "Types", _ContentTypesNs).ConfigureAwait(false);
                    await _WriteDefaultContentTypeAsync(
                            xml,
                            "rels",
                            "application/vnd.openxmlformats-package.relationships+xml"
                        )
                        .ConfigureAwait(false);
                    await _WriteDefaultContentTypeAsync(xml, "xml", "application/xml").ConfigureAwait(false);
                    await _WriteOverrideContentTypeAsync(
                            xml,
                            "/xl/workbook.xml",
                            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"
                        )
                        .ConfigureAwait(false);
                    await _WriteOverrideContentTypeAsync(
                            xml,
                            "/xl/worksheets/sheet1.xml",
                            "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"
                        )
                        .ConfigureAwait(false);
                    await _WriteOverrideContentTypeAsync(
                            xml,
                            "/xl/styles.xml",
                            "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"
                        )
                        .ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                    await xml.WriteEndDocumentAsync().ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        await _WriteEntryAsync(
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
            )
            .ConfigureAwait(false);

        await _WriteEntryAsync(
                archive,
                "xl/workbook.xml",
                async xml =>
                {
                    await xml.WriteStartDocumentAsync().ConfigureAwait(false);
                    await _Start(xml, "workbook", _SpreadsheetNs).ConfigureAwait(false);
                    await xml.WriteAttributeStringAsync(prefix: "xmlns", localName: "r", ns: null, value: _RelNs)
                        .ConfigureAwait(false);
                    await _Start(xml, "sheets", _SpreadsheetNs).ConfigureAwait(false);
                    await _Start(xml, "sheet", _SpreadsheetNs).ConfigureAwait(false);
                    await _Attr(xml, "name", EncodeXstring(sheetName)).ConfigureAwait(false);
                    await _Attr(xml, "sheetId", "1").ConfigureAwait(false);
                    await xml.WriteAttributeStringAsync(prefix: "r", localName: "id", ns: _RelNs, value: "rId1")
                        .ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                    await xml.WriteEndDocumentAsync().ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        await _WriteEntryAsync(
                archive,
                "xl/_rels/workbook.xml.rels",
                static async xml =>
                {
                    await xml.WriteStartDocumentAsync().ConfigureAwait(false);
                    await _Start(xml, "Relationships", _PackageRelNs).ConfigureAwait(false);

                    await _Start(xml, "Relationship", _PackageRelNs).ConfigureAwait(false);
                    await _Attr(xml, "Id", "rId1").ConfigureAwait(false);
                    await _Attr(
                            xml,
                            "Type",
                            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"
                        )
                        .ConfigureAwait(false);
                    await _Attr(xml, "Target", "worksheets/sheet1.xml").ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);

                    await _Start(xml, "Relationship", _PackageRelNs).ConfigureAwait(false);
                    await _Attr(xml, "Id", "rId2").ConfigureAwait(false);
                    await _Attr(
                            xml,
                            "Type",
                            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles"
                        )
                        .ConfigureAwait(false);
                    await _Attr(xml, "Target", "styles.xml").ConfigureAwait(false);
                    await xml.WriteEndElementAsync().ConfigureAwait(false);

                    await xml.WriteEndElementAsync().ConfigureAwait(false);
                    await xml.WriteEndDocumentAsync().ConfigureAwait(false);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        await _WriteEntryAsync(archive, "xl/styles.xml", xml => _WriteStylesXmlAsync(xml, styleMap), cancellationToken)
            .ConfigureAwait(false);
    }

    private static async ValueTask _WriteEntryAsync(
        ZipArchive archive,
        string path,
        Func<XmlWriter, Task> write,
        CancellationToken cancellationToken
    )
    {
        var entry = XlsxArchive.CreateEntry(archive, path);
        await using var stream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var xml = _CreateXmlWriter(stream);
        await write(xml).ConfigureAwait(false);
        await xml.FlushAsync().ConfigureAwait(false);
    }

    private static async Task _WriteDefaultContentTypeAsync(XmlWriter xml, string extension, string contentType)
    {
        await _Start(xml, "Default", _ContentTypesNs).ConfigureAwait(false);
        await _Attr(xml, "Extension", extension).ConfigureAwait(false);
        await _Attr(xml, "ContentType", contentType).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async Task _WriteOverrideContentTypeAsync(XmlWriter xml, string partName, string contentType)
    {
        await _Start(xml, "Override", _ContentTypesNs).ConfigureAwait(false);
        await _Attr(xml, "PartName", partName).ConfigureAwait(false);
        await _Attr(xml, "ContentType", contentType).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async Task _WriteStylesXmlAsync(XmlWriter xml, StyleMap styleMap)
    {
        await xml.WriteStartDocumentAsync().ConfigureAwait(false);
        await _Start(xml, "styleSheet", _SpreadsheetNs).ConfigureAwait(false);

        // 1. Custom number formats
        await _Start(xml, "numFmts", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "count", styleMap.CustomNumFmts.Count.ToString(CultureInfo.InvariantCulture))
            .ConfigureAwait(false);

        foreach (var (numFmtId, formatCode) in styleMap.CustomNumFmts)
        {
            await _Start(xml, "numFmt", _SpreadsheetNs).ConfigureAwait(false);
            await _Attr(xml, "numFmtId", numFmtId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            await _Attr(xml, "formatCode", EncodeXstring(formatCode)).ConfigureAwait(false);
            await xml.WriteEndElementAsync().ConfigureAwait(false);
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false);

        // 2. Fonts: 0 = regular, 1 = bold header
        await _Start(xml, "fonts", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "count", "2").ConfigureAwait(false);
        await _WriteFontAsync(xml, bold: false).ConfigureAwait(false);
        await _WriteFontAsync(xml, bold: true).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);

        // 3. Fills: OOXML requires 0 = none and 1 = gray125
        await _Start(xml, "fills", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "count", "2").ConfigureAwait(false);
        await _WriteFillAsync(xml, "none").ConfigureAwait(false);
        await _WriteFillAsync(xml, "gray125").ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);

        // 4. Borders: 0 = empty
        await _Start(xml, "borders", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "count", "1").ConfigureAwait(false);
        await _Start(xml, "border", _SpreadsheetNs).ConfigureAwait(false);
        await _Start(xml, "left", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await _Start(xml, "right", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await _Start(xml, "top", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await _Start(xml, "bottom", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await _Start(xml, "diagonal", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);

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
        await _Attr(xml, "count", styleMap.CellXfs.Count.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);

        foreach (var (numFmtId, fontId, applyNumberFormat, applyFont) in styleMap.CellXfs)
        {
            await _Start(xml, "xf", _SpreadsheetNs).ConfigureAwait(false);
            await _Attr(xml, "numFmtId", numFmtId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            await _Attr(xml, "fontId", fontId.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
            await _Attr(xml, "fillId", "0").ConfigureAwait(false);
            await _Attr(xml, "borderId", "0").ConfigureAwait(false);
            await _Attr(xml, "xfId", "0").ConfigureAwait(false);
            if (applyNumberFormat)
            {
                await _Attr(xml, "applyNumberFormat", "1").ConfigureAwait(false);
            }

            if (applyFont)
            {
                await _Attr(xml, "applyFont", "1").ConfigureAwait(false);
            }

            await xml.WriteEndElementAsync().ConfigureAwait(false);
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndDocumentAsync().ConfigureAwait(false);
    }

    private static async Task _WriteFontAsync(XmlWriter xml, bool bold)
    {
        await _Start(xml, "font", _SpreadsheetNs).ConfigureAwait(false);
        if (bold)
        {
            await _Start(xml, "b", _SpreadsheetNs).ConfigureAwait(false);
            await xml.WriteEndElementAsync().ConfigureAwait(false);
        }

        await _Start(xml, "sz", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "val", "11").ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);

        await _Start(xml, "name", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "val", "Calibri").ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async Task _WriteFillAsync(XmlWriter xml, string patternType)
    {
        await _Start(xml, "fill", _SpreadsheetNs).ConfigureAwait(false);
        await _Start(xml, "patternFill", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "patternType", patternType).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async ValueTask _WriteWorksheetStartAsync(
        XmlWriter xml,
        IReadOnlyList<TabularColumn> columns,
        TabularWriteOptions options,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        await xml.WriteStartDocumentAsync().ConfigureAwait(false);
        await _Start(xml, "worksheet", _SpreadsheetNs).ConfigureAwait(false);

        await _Start(xml, "sheetViews", _SpreadsheetNs).ConfigureAwait(false);
        await _Start(xml, "sheetView", _SpreadsheetNs).ConfigureAwait(false);
        if (options.Sheet.RightToLeft)
        {
            await _Attr(xml, "rightToLeft", "1").ConfigureAwait(false);
        }

        await _Attr(xml, "tabSelected", "1").ConfigureAwait(false);
        await _Attr(xml, "workbookViewId", "0").ConfigureAwait(false);

        if (options.IncludeHeader && options.Sheet.FreezeHeaderRow && columns.Count > 0)
        {
            await _Start(xml, "pane", _SpreadsheetNs).ConfigureAwait(false);
            await _Attr(xml, "ySplit", "1").ConfigureAwait(false);
            await _Attr(xml, "topLeftCell", "A2").ConfigureAwait(false);
            await _Attr(xml, "activePane", "bottomLeft").ConfigureAwait(false);
            await _Attr(xml, "state", "frozen").ConfigureAwait(false);
            await xml.WriteEndElementAsync().ConfigureAwait(false);
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false); // sheetView
        await xml.WriteEndElementAsync().ConfigureAwait(false); // sheetViews

        await _Start(xml, "sheetFormatPr", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "defaultRowHeight", "15").ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false);

        var hasColumnWidths = false;
        for (var i = 0; i < columns.Count; i++)
        {
            if (columns[i].Width is not null)
            {
                hasColumnWidths = true;
                break;
            }
        }

        if (hasColumnWidths)
        {
            await _Start(xml, "cols", _SpreadsheetNs).ConfigureAwait(false);
            for (var i = 0; i < columns.Count; i++)
            {
                if (columns[i].Width is not { } width)
                {
                    continue;
                }

                var colIndex = (i + 1).ToString(CultureInfo.InvariantCulture);
                await _Start(xml, "col", _SpreadsheetNs).ConfigureAwait(false);
                await _Attr(xml, "min", colIndex).ConfigureAwait(false);
                await _Attr(xml, "max", colIndex).ConfigureAwait(false);
                await _Attr(xml, "width", width.ToString("0.##", CultureInfo.InvariantCulture)).ConfigureAwait(false);
                await _Attr(xml, "customWidth", "1").ConfigureAwait(false);
                await xml.WriteEndElementAsync().ConfigureAwait(false);
            }

            await xml.WriteEndElementAsync().ConfigureAwait(false); // cols
        }

        await _Start(xml, "sheetData", _SpreadsheetNs).ConfigureAwait(false);
    }

    private static async ValueTask _WriteHeaderRowAsync(
        XmlWriter xml,
        IReadOnlyList<TabularColumn> columns,
        int rowIndex
    )
    {
        await _Start(xml, "row", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", rowIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);

        for (var i = 0; i < columns.Count; i++)
        {
            await _WriteInlineStringCellAsync(xml, i, rowIndex, columns[i].EffectiveHeader, _StyleHeaderBold)
                .ConfigureAwait(false);
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async ValueTask _WriteDataRowAsync(
        XmlWriter xml,
        IReadOnlyList<TabularCellValue> row,
        IReadOnlyList<TabularColumn> columns,
        StyleMap styleMap,
        int rowIndex
    )
    {
        Argument.IsNotNull(row);
        var count = columns.Count > 0 ? columns.Count : row.Count;
        Argument.IsLessThanOrEqualTo(count, MaxExcelColumns, _TooManyColumnsMessage, nameof(row));

        await _Start(xml, "row", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", rowIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);

        for (var i = 0; i < count; i++)
        {
            var cell = i < row.Count ? row[i] : TabularCellValue.Empty;
            if (cell.IsEmpty)
            {
                continue;
            }

            var customStyle = i < styleMap.ColumnStyleIndices.Length ? styleMap.ColumnStyleIndices[i] : -1;

            switch (cell.Kind)
            {
                case TabularCellKind.Text:
                    // Always write text as inlineStr; never write a formula cell or prefix a literal apostrophe.
                    await _WriteInlineStringCellAsync(
                            xml,
                            i,
                            rowIndex,
                            cell.TextValue ?? string.Empty,
                            customStyle >= 0 ? customStyle : _StyleGeneral
                        )
                        .ConfigureAwait(false);
                    break;

                case TabularCellKind.Integer:
                    await _WriteNumericCellAsync(
                            xml,
                            i,
                            rowIndex,
                            cell.IntegerValue.ToString(CultureInfo.InvariantCulture),
                            customStyle >= 0 ? customStyle : _StyleInteger
                        )
                        .ConfigureAwait(false);
                    break;

                case TabularCellKind.Decimal:
                    await _WriteNumericCellAsync(
                            xml,
                            i,
                            rowIndex,
                            cell.DecimalValue.ToString(CultureInfo.InvariantCulture),
                            customStyle >= 0 ? customStyle : _StyleDecimal
                        )
                        .ConfigureAwait(false);
                    break;

                case TabularCellKind.Double:
                    if (double.IsNaN(cell.DoubleValue) || double.IsInfinity(cell.DoubleValue))
                    {
                        await _WriteInlineStringCellAsync(
                                xml,
                                i,
                                rowIndex,
                                cell.DoubleValue.ToString(CultureInfo.InvariantCulture),
                                _StyleGeneral
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _WriteNumericCellAsync(
                                xml,
                                i,
                                rowIndex,
                                cell.DoubleValue.ToString("G", CultureInfo.InvariantCulture),
                                customStyle >= 0 ? customStyle : _StyleGeneral
                            )
                            .ConfigureAwait(false);
                    }

                    break;

                case TabularCellKind.Boolean:
                    await _WriteBooleanCellAsync(xml, i, rowIndex, cell.BooleanValue).ConfigureAwait(false);
                    break;

                case TabularCellKind.DateOnly:
                {
                    if (TryToExcelSerialDate(cell.DateOnlyValue.ToDateTime(TimeOnly.MinValue), out var serial))
                    {
                        await _WriteNumericCellAsync(
                                xml,
                                i,
                                rowIndex,
                                serial.ToString("G17", CultureInfo.InvariantCulture),
                                customStyle >= 0 ? customStyle : _StyleDate
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _WriteInlineStringCellAsync(
                                xml,
                                i,
                                rowIndex,
                                cell.DateOnlyValue.ToString("O", CultureInfo.InvariantCulture),
                                customStyle >= 0 ? customStyle : _StyleGeneral
                            )
                            .ConfigureAwait(false);
                    }

                    break;
                }

                case TabularCellKind.DateTime:
                {
                    if (TryToExcelSerialDate(cell.DateTimeValue, out var serial))
                    {
                        await _WriteNumericCellAsync(
                                xml,
                                i,
                                rowIndex,
                                serial.ToString("G17", CultureInfo.InvariantCulture),
                                customStyle >= 0 ? customStyle : _StyleDateTime
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _WriteInlineStringCellAsync(
                                xml,
                                i,
                                rowIndex,
                                cell.DateTimeValue.ToString("O", CultureInfo.InvariantCulture),
                                customStyle >= 0 ? customStyle : _StyleGeneral
                            )
                            .ConfigureAwait(false);
                    }

                    break;
                }

                case TabularCellKind.DateTimeOffset:
                {
                    if (TryToExcelSerialDate(cell.DateTimeOffsetValue.UtcDateTime, out var serial))
                    {
                        await _WriteNumericCellAsync(
                                xml,
                                i,
                                rowIndex,
                                serial.ToString("G17", CultureInfo.InvariantCulture),
                                customStyle >= 0 ? customStyle : _StyleDateTime
                            )
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await _WriteInlineStringCellAsync(
                                xml,
                                i,
                                rowIndex,
                                cell.DateTimeOffsetValue.ToString("O", CultureInfo.InvariantCulture),
                                customStyle >= 0 ? customStyle : _StyleGeneral
                            )
                            .ConfigureAwait(false);
                    }

                    break;
                }

                case TabularCellKind.Formula:
                    await _WriteFormulaCellAsync(
                            xml,
                            i,
                            rowIndex,
                            cell.FormulaValue!,
                            customStyle >= 0 ? customStyle : _StyleGeneral
                        )
                        .ConfigureAwait(false);
                    break;
            }
        }

        await xml.WriteEndElementAsync().ConfigureAwait(false);
    }

    private static async ValueTask _WriteInlineStringCellAsync(
        XmlWriter xml,
        int columnIndex,
        int rowIndex,
        string value,
        int styleIndex
    )
    {
        var sanitized = EncodeXstring(value);

        await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", CellRef(columnIndex, rowIndex)).ConfigureAwait(false);
        if (styleIndex != _StyleGeneral)
        {
            await _Attr(xml, "s", styleIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        await _Attr(xml, "t", "inlineStr").ConfigureAwait(false);
        await _Start(xml, "is", _SpreadsheetNs).ConfigureAwait(false);
        await _Start(xml, "t", _SpreadsheetNs).ConfigureAwait(false);
        if (sanitized.Length > 0 && (char.IsWhiteSpace(sanitized[0]) || char.IsWhiteSpace(sanitized[^1])))
        {
            await xml.WriteAttributeStringAsync(prefix: "xml", localName: "space", ns: null, value: "preserve")
                .ConfigureAwait(false);
        }

        await xml.WriteStringAsync(sanitized).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false); // t
        await xml.WriteEndElementAsync().ConfigureAwait(false); // is
        await xml.WriteEndElementAsync().ConfigureAwait(false); // c
    }

    private static async ValueTask _WriteNumericCellAsync(
        XmlWriter xml,
        int columnIndex,
        int rowIndex,
        string invariantValue,
        int styleIndex
    )
    {
        await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", CellRef(columnIndex, rowIndex)).ConfigureAwait(false);
        if (styleIndex != _StyleGeneral)
        {
            await _Attr(xml, "s", styleIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        await _Start(xml, "v", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteStringAsync(invariantValue).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false); // v
        await xml.WriteEndElementAsync().ConfigureAwait(false); // c
    }

    private static async ValueTask _WriteFormulaCellAsync(
        XmlWriter xml,
        int columnIndex,
        int rowIndex,
        string formula,
        int styleIndex
    )
    {
        await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", CellRef(columnIndex, rowIndex)).ConfigureAwait(false);
        if (styleIndex != _StyleGeneral)
        {
            await _Attr(xml, "s", styleIndex.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
        }

        await _Start(xml, "f", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteStringAsync(SanitizeXmlString(formula)).ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false); // f
        await xml.WriteEndElementAsync().ConfigureAwait(false); // c
    }

    private static async ValueTask _WriteBooleanCellAsync(XmlWriter xml, int columnIndex, int rowIndex, bool value)
    {
        await _Start(xml, "c", _SpreadsheetNs).ConfigureAwait(false);
        await _Attr(xml, "r", CellRef(columnIndex, rowIndex)).ConfigureAwait(false);
        await _Attr(xml, "t", "b").ConfigureAwait(false);
        await _Start(xml, "v", _SpreadsheetNs).ConfigureAwait(false);
        await xml.WriteStringAsync(value ? "1" : "0").ConfigureAwait(false);
        await xml.WriteEndElementAsync().ConfigureAwait(false); // v
        await xml.WriteEndElementAsync().ConfigureAwait(false); // c
    }

    private static async ValueTask _WriteWorksheetEndAsync(XmlWriter xml)
    {
        await xml.WriteEndElementAsync().ConfigureAwait(false); // sheetData
        await xml.WriteEndElementAsync().ConfigureAwait(false); // worksheet
        await xml.WriteEndDocumentAsync().ConfigureAwait(false);
    }

    internal static bool TryToExcelSerialDate(DateTime value, out double serial)
    {
        if (value < _ExcelEpoch)
        {
            serial = 0;
            return false;
        }

        var oa = value.ToOADate();
        // Excel's 1900 date system treats 1900-02-29 as valid (serial 60), so dates in [1900-01-01, 1900-03-01) are offset by 1.
        serial = oa < 61.0 ? oa - 1.0 : oa;
        return true;
    }

    private static void _ValidateColumns(IReadOnlyList<TabularColumn> columns)
    {
        Argument.IsLessThanOrEqualTo(columns.Count, MaxExcelColumns, _TooManyColumnsMessage, nameof(columns));

        foreach (var column in columns)
        {
            Argument.IsNotNull(column);
            EnsureColumnWidth(column.Width, "Column width must be from 0.01 to 255.", nameof(columns));
        }
    }

    internal static void EnsureColumnWidth(double? width, string message, string paramName) =>
        EnsureSize(width, MinExcelSize, MaxExcelColumnWidth, message, paramName);

    /// <summary>Refuses a size that Excel does not accept. A size that is not set passes.</summary>
    internal static void EnsureSize(double? size, double minimum, double maximum, string message, string paramName)
    {
        if (size is { } value)
        {
            Argument.IsInclusiveBetween(value, minimum, maximum, message, paramName);
        }
    }

    internal static string CellRef(int zeroBasedCol, int oneBasedRow)
    {
        Argument.IsInRangeFor(zeroBasedCol, MaxExcelColumns);
        Argument.IsGreaterThanOrEqualTo(oneBasedRow, 1);
        Argument.IsLessThanOrEqualTo(oneBasedRow, MaxExcelRows);

        Span<char> colBuf = stackalloc char[4];
        var pos = colBuf.Length;
        var col = zeroBasedCol + 1;
        while (col > 0)
        {
            col--;
            colBuf[--pos] = (char)('A' + (col % 26));
            col /= 26;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{colBuf[pos..]}{oneBasedRow}");
    }

    internal static string ValidateSheetName(string sheetName, string paramName)
    {
        if (sheetName is not null && HasIllegalXmlOrControlChars(sheetName))
        {
            throw new ArgumentException(
                "Worksheet name must not contain control characters or illegal XML characters.",
                paramName
            );
        }

        var trimmed = string.IsNullOrWhiteSpace(sheetName) ? "Sheet1" : sheetName.Trim();
        if (trimmed.Length > 31)
        {
            throw new ArgumentException("Worksheet name must be at most 31 characters.", paramName);
        }

        if (trimmed.AsSpan().ContainsAny(_InvalidSheetNameChars))
        {
            throw new ArgumentException("Worksheet name must not contain any of: : \\ / ? * [ ]", paramName);
        }

        if (trimmed[0] == '\'' || trimmed[^1] == '\'')
        {
            throw new ArgumentException("Worksheet name must not start or end with an apostrophe (').", paramName);
        }

        if (string.Equals(trimmed, "History", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Worksheet name 'History' is reserved by Excel.", paramName);
        }

        return trimmed;
    }

    internal static bool HasIllegalXmlOrControlChars(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }

                return true;
            }

            if (char.IsLowSurrogate(c) || char.IsControl(c) || !XmlConvert.IsXmlChar(c))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Strips characters illegal in XML 1.0 (control chars other than HT/LF/CR and unpaired surrogates).</summary>
    internal static string SanitizeXmlString(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var needsClean = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    i++;
                    continue;
                }

                needsClean = true;
                break;
            }

            if (char.IsLowSurrogate(c) || !XmlConvert.IsXmlChar(c))
            {
                needsClean = true;
                break;
            }
        }

        if (!needsClean)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(value[++i]);
                }

                continue;
            }

            if (!char.IsLowSurrogate(c) && XmlConvert.IsXmlChar(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Strips XML 1.0 illegal characters and escapes literal OOXML <c>ST_Xstring</c> escape sequences
    /// (<c>_xHHHH_</c>) as <c>_x005F_xHHHH_</c> so Excel preserves them verbatim instead of decoding them.
    /// </summary>
    internal static string EncodeXstring(string value)
    {
        var sanitized = SanitizeXmlString(value);
        if (sanitized.Length < 7)
        {
            return sanitized;
        }

        var firstEscape = -1;
        for (var i = 0; i <= sanitized.Length - 7; i++)
        {
            if (_IsXstringEscapeAt(sanitized, i))
            {
                firstEscape = i;
                break;
            }
        }

        if (firstEscape < 0)
        {
            return sanitized;
        }

        var sb = new StringBuilder(sanitized.Length + 16);
        sb.Append(sanitized, 0, firstEscape);

        for (var i = firstEscape; i < sanitized.Length; i++)
        {
            if (i <= sanitized.Length - 7 && _IsXstringEscapeAt(sanitized, i))
            {
                sb.Append("_x005F_");
            }
            else
            {
                sb.Append(sanitized[i]);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Decodes OOXML <c>ST_Xstring</c> escape sequences (<c>_xHHHH_</c>) back into their UTF-16 code units, matching
    /// Excel's decoding for attributes such as worksheet names that Sylvan.Data.Excel returns raw.
    /// </summary>
    internal static string DecodeXstring(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 7)
        {
            return value;
        }

        var firstEscape = -1;
        for (var i = 0; i <= value.Length - 7; i++)
        {
            if (_IsXstringEscapeAt(value, i))
            {
                firstEscape = i;
                break;
            }
        }

        if (firstEscape < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length);
        sb.Append(value, 0, firstEscape);

        for (var i = firstEscape; i < value.Length; i++)
        {
            if (i <= value.Length - 7 && _IsXstringEscapeAt(value, i))
            {
                var codeUnit = (char)(
                    (_HexValue(value[i + 2]) << 12)
                    | (_HexValue(value[i + 3]) << 8)
                    | (_HexValue(value[i + 4]) << 4)
                    | _HexValue(value[i + 5])
                );
                sb.Append(codeUnit);
                i += 6;
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }

    private static int _HexValue(char c) =>
        c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => 0,
        };

    private static bool _IsXstringEscapeAt(string value, int index)
    {
        return value[index] == '_'
            && value[index + 1] == 'x'
            && value[index + 6] == '_'
            && char.IsAsciiHexDigit(value[index + 2])
            && char.IsAsciiHexDigit(value[index + 3])
            && char.IsAsciiHexDigit(value[index + 4])
            && char.IsAsciiHexDigit(value[index + 5]);
    }

    /// <summary>Strips characters illegal in XML 1.0 and returns <see langword="null" /> when nothing readable is left.</summary>
    internal static string? SanitizeOrNull(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var sanitized = SanitizeXmlString(value);
        return string.IsNullOrWhiteSpace(sanitized) ? null : sanitized;
    }

    private static StyleMap _BuildStyleMap(IReadOnlyList<TabularColumn> columns, TabularSheetOptions sheet)
    {
        var customNumFmts = new List<(int NumFmtId, string FormatCode)>();
        var numFmtLookup = new Dictionary<string, int>(StringComparer.Ordinal);
        var nextNumFmtId = _FirstCustomNumFmtId;

        int registerNumFmt(string code)
        {
            if (numFmtLookup.TryGetValue(code, out var existing))
            {
                return existing;
            }

            var id = nextNumFmtId++;
            numFmtLookup[code] = id;
            customNumFmts.Add((id, code));
            return id;
        }

        var dateFmtId = registerNumFmt(SanitizeOrNull(sheet.DateFormat) ?? "yyyy-mm-dd");
        var dateTimeFmtId = registerNumFmt(SanitizeOrNull(sheet.DateTimeFormat) ?? "yyyy-mm-dd hh:mm:ss");
        var decimalFmtId = registerNumFmt(SanitizeOrNull(sheet.DecimalFormat) ?? "0.00");
        var integerFmtId = registerNumFmt("0");

        var cellXfs = new List<(int NumFmtId, int FontId, bool ApplyNumberFormat, bool ApplyFont)>
        {
            (0, 0, false, false), // 0: General
            (0, 1, false, true), // 1: Bold Header
            (dateFmtId, 0, true, false), // 2: Date
            (dateTimeFmtId, 0, true, false), // 3: DateTime
            (decimalFmtId, 0, true, false), // 4: Decimal
            (integerFmtId, 0, true, false), // 5: Integer
        };

        var xfByNumFmtId = new Dictionary<int, int>
        {
            [dateFmtId] = _StyleDate,
            [dateTimeFmtId] = _StyleDateTime,
            [decimalFmtId] = _StyleDecimal,
            [integerFmtId] = _StyleInteger,
        };

        var columnStyleIndices = new int[columns.Count];
        for (var i = 0; i < columns.Count; i++)
        {
            var customCode = SanitizeOrNull(columns[i].NumberFormat);
            if (customCode is null)
            {
                columnStyleIndices[i] = -1;
                continue;
            }

            var fmtId = registerNumFmt(customCode);
            if (!xfByNumFmtId.TryGetValue(fmtId, out var xfIndex))
            {
                xfIndex = cellXfs.Count;
                cellXfs.Add((fmtId, 0, true, false));
                xfByNumFmtId[fmtId] = xfIndex;
            }

            columnStyleIndices[i] = xfIndex;
        }

        return new StyleMap(customNumFmts, cellXfs, columnStyleIndices);
    }

    private sealed record StyleMap(
        List<(int NumFmtId, string FormatCode)> CustomNumFmts,
        List<(int NumFmtId, int FontId, bool ApplyNumberFormat, bool ApplyFont)> CellXfs,
        int[] ColumnStyleIndices
    );
}
