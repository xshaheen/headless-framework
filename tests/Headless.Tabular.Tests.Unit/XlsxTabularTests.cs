// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using AwesomeAssertions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Headless.IO;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

public sealed class XlsxTabularTests : TestBase
{
    private static (ITabularReader Reader, ITabularWriter Writer) _CreateServices()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular();
        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<ITabularReader>(), sp.GetRequiredService<ITabularWriter>());
    }

    [Fact]
    public async Task should_write_valid_rtl_xlsx_with_custom_formats_non_seekable_stream_and_zero_openxml_errors()
    {
        var (reader, writer) = _CreateServices();

        TabularColumn[] columns =
        [
            new()
            {
                Key = "name",
                Header = "الاسم",
                Width = 24,
            },
            new()
            {
                Key = "date",
                Header = "التاريخ",
                Width = 14,
            },
            new()
            {
                Key = "amount",
                Header = "المبلغ",
                NumberFormat = "#,##0.00",
                Width = 16,
            },
            new() { Key = "qty", Header = "الكمية" },
            new() { Key = "active", Header = "نشط" },
            new() { Key = "formulaText", Header = "نص" },
        ];

        IReadOnlyList<TabularCellValue>[] rows =
        [
            [
                "منتج\0\u000Bأول", // contains XML 1.0 illegal chars that must be stripped
                new DateOnly(2026, 12, 21),
                1234.50m,
                42,
                true,
                "=HYPERLINK(\"https://example.test\",\"evil\")", // must remain inlineStr, no leading apostrophe
            ],
            ["  منتج ثاني  ", new DateOnly(2026, 1, 15), -99.95m, 0, false, "=SUM(A1:A2)"],
        ];

        var writeOptions = new TabularWriteOptions
        {
            Sheet = new TabularSheetOptions
            {
                SheetName = "تقرير",
                RightToLeft = true,
                FreezeHeaderRow = true,
                DateFormat = "yyyy-mm-dd",
                DecimalFormat = "0.00",
            },
        };

        // Stream directly into a NonSeekableStream to prove HTTP-response streaming works without buffering.
        byte[] xlsxBytes;
        await using (var raw = new MemoryStream())
        await using (var nonSeekable = new NonSeekableStream(raw))
        {
            await writer.WriteAsync(nonSeekable, TabularFormat.Xlsx, columns, rows, writeOptions, AbortToken);
            xlsxBytes = raw.ToArray();
        }

        await using var backing = new MemoryStream(xlsxBytes, writable: false);

        // 1. Validate with OpenXmlValidator (Office2019) == 0 schema errors!
        backing.Position = 0;
        using (var doc = SpreadsheetDocument.Open(backing, isEditable: false))
        {
            var validator = new OpenXmlValidator(FileFormatVersions.Office2019);
            var validationErrors = validator.Validate(doc, AbortToken).ToList();
            validationErrors.Should().BeEmpty();

            var worksheet = doc.WorkbookPart!.WorksheetParts.Single().Worksheet!;
            var sheetView = worksheet.SheetViews!.Elements<DocumentFormat.OpenXml.Spreadsheet.SheetView>().Single();
            sheetView.RightToLeft.Should().NotBeNull();
            sheetView.RightToLeft!.Value.Should().BeTrue();
        }

        // 2. Verify raw sheet XML has zero <f> formula elements and no leading apostrophe on "=HYPERLINK".
        backing.Position = 0;
        using (var zip = new ZipArchive(backing, ZipArchiveMode.Read, leaveOpen: true))
        {
            var sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")!;
            await using var entryStream = await sheetEntry.OpenAsync(AbortToken);
            using var sr = new StreamReader(entryStream, Encoding.UTF8);
            var xmlText = await sr.ReadToEndAsync(AbortToken);
            xmlText.Should().NotContain("<f>");
            xmlText.Should().NotContain("'=HYPERLINK");
            xmlText.Should().Contain("rightToLeft=\"1\"");
        }

        // 3. Round-trip read back via Sylvan-backed XlsxTabularReader.
        backing.Position = 0;
        await using var rowReader = await reader.OpenAsync(
            backing,
            TabularFormat.Xlsx,
            new TabularReadOptions { SheetName = "تقرير" },
            AbortToken
        );

        rowReader.Headers.Should().Equal("الاسم", "التاريخ", "المبلغ", "الكمية", "نشط", "نص");
        var readBack = new List<TabularRow>();
        await foreach (var row in rowReader.ReadRowsAsync(AbortToken))
        {
            readBack.Add(row);
        }

        readBack.Should().HaveCount(2);
        readBack[0].GetString("الاسم").Should().Be("منتجأول"); // illegal control chars stripped
        readBack[0].GetString("المبلغ").Should().Be("1234.5");
        readBack[0].GetString("الكمية").Should().Be("42");
        readBack[0].GetString("نشط").Should().Be("true");
        readBack[0].GetString("نص").Should().Be("=HYPERLINK(\"https://example.test\",\"evil\")");
        readBack[1].GetString("الاسم").Should().Be("  منتج ثاني  ");
        readBack[1].GetString("المبلغ").Should().Be("-99.95");
        readBack[1].GetString("نص").Should().Be("=SUM(A1:A2)");
    }

    [Fact]
    public async Task should_format_non_dyadic_numeric_cells_without_floating_point_noise()
    {
        var (reader, writer) = _CreateServices();

        TabularColumn[] columns =
        [
            new() { Key = "price", Header = "Price" },
            new() { Key = "discount", Header = "Discount" },
            new() { Key = "ratio", Header = "Ratio" },
            new() { Key = "rawDouble", Header = "RawDouble" },
        ];

        IReadOnlyList<TabularCellValue>[] rows =
        [
            [19.99m, 99.95m, 0.10m, 19.99d],
            [-99.95m, 0.30m, 1234.50m, 0.1d],
        ];

        await using var xlsx = new MemoryStream();
        await writer.WriteAsync(xlsx, TabularFormat.Xlsx, columns, rows, cancellationToken: AbortToken);

        // Verify double cells in raw XML also avoid G17 trailing noise.
        xlsx.Position = 0;
        using (var zip = new ZipArchive(xlsx, ZipArchiveMode.Read, leaveOpen: true))
        {
            await using var entryStream = await zip.GetEntry("xl/worksheets/sheet1.xml")!.OpenAsync(AbortToken);
            using var sr = new StreamReader(entryStream, Encoding.UTF8);
            var xmlText = await sr.ReadToEndAsync(AbortToken);
            xmlText.Should().NotContain("19.989999999999998");
            xmlText.Should().NotContain("0.10000000000000001");
        }

        // Invariant culture read-back.
        xlsx.Position = 0;
        await using (var rowReader = await reader.OpenAsync(xlsx, TabularFormat.Xlsx, cancellationToken: AbortToken))
        {
            var readBack = new List<TabularRow>();
            await foreach (var row in rowReader.ReadRowsAsync(AbortToken))
            {
                readBack.Add(row);
            }

            readBack.Should().HaveCount(2);
            readBack[0].GetString("Price").Should().Be("19.99");
            readBack[0].GetString("Discount").Should().Be("99.95");
            readBack[0].GetString("Ratio").Should().Be("0.1");
            readBack[0].GetString("RawDouble").Should().Be("19.99");
            readBack[1].GetString("Price").Should().Be("-99.95");
            readBack[1].GetString("Discount").Should().Be("0.3");
            readBack[1].GetString("Ratio").Should().Be("1234.5");
            readBack[1].GetString("RawDouble").Should().Be("0.1");
        }

        // Explicit decimal-comma culture read-back.
        xlsx.Position = 0;
        var deCulture = CultureInfo.GetCultureInfo("de-DE");
        await using (
            var rowReader = await reader.OpenAsync(
                xlsx,
                TabularFormat.Xlsx,
                new TabularReadOptions { Culture = deCulture },
                AbortToken
            )
        )
        {
            var readBack = new List<TabularRow>();
            await foreach (var row in rowReader.ReadRowsAsync(AbortToken))
            {
                readBack.Add(row);
            }

            readBack[0].GetString("Price").Should().Be("19,99");
            readBack[0].GetString("Discount").Should().Be("99,95");
        }
    }

    [Fact]
    public async Task should_reject_corrupt_xlsx_xml_with_invalid_archive_error()
    {
        var (reader, writer) = _CreateServices();

        await using var validXlsx = new MemoryStream();
        await writer.WriteAsync(
            validXlsx,
            TabularFormat.Xlsx,
            [new TabularColumn { Key = "a", Header = "A" }],
            [
                ["row1"],
                ["row2"],
            ],
            cancellationToken: AbortToken
        );
        var validBytes = validXlsx.ToArray();

        // 1. Corrupt xl/workbook.xml on a non-seekable stream (buffered MemoryStream path).
        var corruptWorkbook = _ReplaceZipEntry(validBytes, "xl/workbook.xml", "<workbook><unclosed");
        await using (var raw = new MemoryStream(corruptWorkbook))
        await using (var nonSeekable = new NonSeekableStream(raw))
        {
            var act = () => reader.OpenAsync(nonSeekable, TabularFormat.Xlsx, cancellationToken: AbortToken).AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularInvalidArchive);
            ex.Which.InnerException.Should().BeOfType<XmlException>();
        }

        // 2. Corrupt xl/worksheets/sheet1.xml before headers.
        var corruptSheetStart = _ReplaceZipEntry(
            validBytes,
            "xl/worksheets/sheet1.xml",
            "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><broken"
        );
        await using (var s = new MemoryStream(corruptSheetStart))
        {
            var act = async () =>
            {
                await using var r = await reader.OpenAsync(s, TabularFormat.Xlsx, cancellationToken: AbortToken);
                await foreach (var _ in r.ReadRowsAsync(AbortToken)) { }
            };
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularInvalidArchive);
            ex.Which.InnerException.Should().BeOfType<XmlException>();
        }

        // 3. Corrupt xl/worksheets/sheet1.xml after a valid header row (fails during ReadRowsAsync).
        var corruptSheetMid = _ReplaceZipEntry(
            validBytes,
            "xl/worksheets/sheet1.xml",
            "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>"
                + "<row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>A</t></is></c></row>"
                + "<row r=\"2\"><c r=\"A2\" t=\"inlineStr\"><is><t>broken"
        );
        await using (var s = new MemoryStream(corruptSheetMid))
        {
            await using var r = await reader.OpenAsync(s, TabularFormat.Xlsx, cancellationToken: AbortToken);
            r.Headers.Should().Equal("A");
            var act = async () =>
            {
                await foreach (var _ in r.ReadRowsAsync(AbortToken)) { }
            };
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularInvalidArchive);
            ex.Which.InnerException.Should().BeOfType<XmlException>();
        }

        // 4. Cancellation on a non-seekable stream propagates OperationCanceledException without wrapping.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await using (var raw = new MemoryStream(validBytes))
        await using (var nonSeekable = new NonSeekableStream(raw))
        {
            var act = () => reader.OpenAsync(nonSeekable, TabularFormat.Xlsx, cancellationToken: cts.Token).AsTask();
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
    }

    [Fact]
    public async Task should_enforce_max_record_length_on_headers_and_before_trimming_whitespace()
    {
        var (reader, writer) = _CreateServices();

        // 1. Oversized header row.
        await using (var xlsx = new MemoryStream())
        {
            await writer.WriteAsync(
                xlsx,
                TabularFormat.Xlsx,
                [new TabularColumn { Key = "h", Header = new string('H', 40) }],
                [
                    ["ok"],
                ],
                cancellationToken: AbortToken
            );

            xlsx.Position = 0;
            var act = () =>
                reader
                    .OpenAsync(
                        xlsx,
                        TabularFormat.Xlsx,
                        new TabularReadOptions { Limits = new TabularLimitsOptions { MaxRecordLength = 20 } },
                        AbortToken
                    )
                    .AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularRecordLengthExceeded);
            ex.Which.RowNumber.Should().Be(1);
        }

        // 2. Whitespace-padded header exceeding MaxRecordLength even when TrimWhitespace = true.
        await using (var xlsx = new MemoryStream())
        {
            await writer.WriteAsync(
                xlsx,
                TabularFormat.Xlsx,
                [new TabularColumn { Key = "h", Header = new string(' ', 30) + "H" }],
                [
                    ["ok"],
                ],
                cancellationToken: AbortToken
            );

            xlsx.Position = 0;
            var act = () =>
                reader
                    .OpenAsync(
                        xlsx,
                        TabularFormat.Xlsx,
                        new TabularReadOptions
                        {
                            TrimWhitespace = true,
                            Limits = new TabularLimitsOptions { MaxRecordLength = 20 },
                        },
                        AbortToken
                    )
                    .AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularRecordLengthExceeded);
            ex.Which.RowNumber.Should().Be(1);
        }

        // 3. Whitespace-padded data cell exceeding MaxRecordLength when TrimWhitespace = true.
        await using (var xlsx = new MemoryStream())
        {
            await writer.WriteAsync(
                xlsx,
                TabularFormat.Xlsx,
                [new TabularColumn { Key = "a", Header = "A" }],
                [
                    [new string(' ', 35) + "x"],
                ],
                cancellationToken: AbortToken
            );

            xlsx.Position = 0;
            await using var rowReader = await reader.OpenAsync(
                xlsx,
                TabularFormat.Xlsx,
                new TabularReadOptions
                {
                    TrimWhitespace = true,
                    Limits = new TabularLimitsOptions { MaxRecordLength = 20 },
                },
                AbortToken
            );

            var act = async () =>
            {
                await foreach (var _ in rowReader.ReadRowsAsync(AbortToken)) { }
            };
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularRecordLengthExceeded);
            ex.Which.RowNumber.Should().Be(2);
        }
    }

    [Fact]
    public async Task should_throw_sheet_not_found_when_opening_zero_worksheet_workbook_with_default_sheet_index()
    {
        var (reader, writer) = _CreateServices();

        await using var validXlsx = new MemoryStream();
        await writer.WriteAsync(
            validXlsx,
            TabularFormat.Xlsx,
            [new TabularColumn { Key = "a", Header = "A" }],
            [
                ["1"],
            ],
            cancellationToken: AbortToken
        );

        var zeroSheetXlsx = _ReplaceZipEntry(
            validXlsx.ToArray(),
            "xl/workbook.xml",
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" "
                + "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">"
                + "<sheets /></workbook>"
        );

        await using var s = new MemoryStream(zeroSheetXlsx);
        var act = () => reader.OpenAsync(s, TabularFormat.Xlsx, cancellationToken: AbortToken).AsTask();
        var ex = await act.Should().ThrowAsync<TabularException>();
        ex.Which.Code.Should().Be(TabularErrors.Codes.TabularSheetNotFound);
    }

    [Fact]
    public async Task should_escape_ooxml_xstring_sequences_in_inline_strings_without_corrupting_formulas()
    {
        var (reader, writer) = _CreateServices();

        TabularColumn[] columns =
        [
            new() { Key = "code", Header = "hdr_x0041_col" },
            new() { Key = "file", Header = "File" },
            new() { Key = "overlap", Header = "Overlap" },
            new() { Key = "escaped", Header = "Escaped" },
            new() { Key = "stripped", Header = "Stripped" },
            new() { Key = "formula", Header = "Formula" },
        ];

        IReadOnlyList<TabularCellValue>[] rows =
        [
            [
                "code_x0041_end",
                "img_x0020_1.png",
                "_x0041_x0042_",
                "_x005F_x0041_",
                "_x00\041_",
                TabularCellValue.Formula("SUM(a_x0041_b)"),
            ],
        ];

        await using var xlsx = new MemoryStream();
        await writer.WriteAsync(xlsx, TabularFormat.Xlsx, columns, rows, cancellationToken: AbortToken);

        // 1. Validate raw XML contains ST_Xstring-escaped text and untouched formula.
        xlsx.Position = 0;
        using (var zip = new ZipArchive(xlsx, ZipArchiveMode.Read, leaveOpen: true))
        {
            await using var entryStream = await zip.GetEntry("xl/worksheets/sheet1.xml")!.OpenAsync(AbortToken);
            using var sr = new StreamReader(entryStream, Encoding.UTF8);
            var xmlText = await sr.ReadToEndAsync(AbortToken);

            xmlText.Should().Contain("<t>hdr_x005F_x0041_col</t>");
            xmlText.Should().Contain("<t>code_x005F_x0041_end</t>");
            xmlText.Should().Contain("<t>img_x005F_x0020_1.png</t>");
            xmlText.Should().Contain("<t>_x005F_x0041_x005F_x0042_</t>");
            xmlText.Should().Contain("<t>_x005F_x005F_x005F_x0041_</t>");
            xmlText.Should().Contain("<t>_x005F_x0041_</t>");
            xmlText.Should().Contain("<f>SUM(a_x0041_b)</f>");
        }

        // 2. Verify round-trip read back through ITabularReader.
        xlsx.Position = 0;
        await using var rowReader = await reader.OpenAsync(xlsx, TabularFormat.Xlsx, cancellationToken: AbortToken);
        rowReader.Headers[0].Should().Be("hdr_x0041_col");
        var readBack = new List<TabularRow>();
        await foreach (var row in rowReader.ReadRowsAsync(AbortToken))
        {
            readBack.Add(row);
        }

        readBack.Should().ContainSingle();
        readBack[0].GetString(0).Should().Be("code_x0041_end");
        readBack[0].GetString(1).Should().Be("img_x0020_1.png");
        readBack[0].GetString(2).Should().Be("_x0041_x0042_");
        readBack[0].GetString(3).Should().Be("_x005F_x0041_");
        readBack[0].GetString(4).Should().Be("_x0041_");
    }

    [Theory]
    [InlineData(false, "1990-05-01")]
    [InlineData(true, "1994-05-02")]
    public async Task should_read_a_date_formatted_cell_as_iso8601_in_the_workbook_date_system(
        bool date1904,
        string expected
    )
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Text("A1", "date")) + _Row(2, """<c r="A2" s="1"><v>32994</v></c>"""),
            date1904: date1904
        );

        var (values, errors) = await _ReadAsync(workbook);

        values.Should().ContainSingle().Which.Should().Equal(expected);
        errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("dd/mm/yyyy hh:mm", "32994.5", "1990-05-01T12:00:00.0000000")]
    [InlineData("h:mm d/m/yyyy", "32994.5", "1990-05-01T12:00:00.0000000")]
    [InlineData("h:mm d/m/yyyy", "32994", "1990-05-01")]
    [InlineData("h:mm d/m/yyyy", "0.5", "0.5")]
    [InlineData("h:mm", "32994.5", "32994.5")]
    [InlineData("h:mm \"day\"", "32994.5", "32994.5")]
    [InlineData("h:mm yyyy", "32994.5", "1990-05-01T12:00:00.0000000")]
    [InlineData("h:mm *d", "32994.5", "32994.5")]
    [InlineData("0.00 _d", "32994.5", "32994.5")]
    [InlineData("#,##0.00_m", "32994.5", "32994.5")]
    [InlineData("0.00 *d", "32994.5", "32994.5")]
    [InlineData("MM:SS", "32994.5", "32994.5")]
    [InlineData("[mm]:ss", "32994.5", "32994.5")]
    [InlineData("#,##0;[Red]d", "32994.5", "32994.5")]
    [InlineData("#,##0 AED", "32994", "32994")]
    [InlineData("mmmm", "32994", "1990-05-01")]
    [InlineData("[$-409]yyyy-mm-dd;[Red]\"N/A\"", "32994", "1990-05-01")]
    [InlineData("h:mm \\d", "32994.5", "32994.5")]
    [InlineData("h:mm _d", "32994.5", "32994.5")]
    [InlineData("[Red]h:mm", "32994.5", "32994.5")]
    public async Task should_treat_a_custom_format_as_a_date_only_when_it_shows_a_day_or_year(
        string numberFormat,
        string serial,
        string expected
    )
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Text("A1", "value")) + _Row(2, $"""<c r="A2" s="2"><v>{serial}</v></c>"""),
            numberFormat
        );

        // A non-Gregorian calendar with invariant digits, so only the calendar differs between platforms.
        var culture = (CultureInfo)CultureInfo.GetCultureInfo("ar-SA").Clone();
        culture.NumberFormat = NumberFormatInfo.InvariantInfo;

        var (values, _) = await _ReadAsync(workbook, new TabularReadOptions { Culture = culture });

        values.Should().ContainSingle().Which.Should().Equal(expected);
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("0.5", "0.5")]
    [InlineData("60", "60")]
    [InlineData("-1", "-1")]
    [InlineData("99999999", "99999999")]
    [InlineData("NaN", "NaN")]
    public async Task should_keep_a_date_formatted_serial_outside_the_calendar_as_a_number(
        string serial,
        string expected
    )
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Text("A1", "date")) + _Row(2, $"""<c r="A2" s="1"><v>{serial}</v></c>""")
        );

        var (values, _) = await _ReadAsync(workbook);

        values.Should().ContainSingle().Which.Should().Equal(expected);
    }

    [Fact]
    public async Task should_read_a_cell_with_an_undeclared_style_as_a_number()
    {
        var workbook = _BuildWorkbook(_Row(1, _Text("A1", "value")) + _Row(2, """<c r="A2" s="99"><v>32994</v></c>"""));

        var (values, errors) = await _ReadAsync(workbook);

        values.Should().ContainSingle().Which.Should().Equal("32994");
        errors.Should().BeEmpty();
    }

    [Fact]
    public async Task should_read_date_typed_cells_as_iso8601()
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Text("A1", "date"), _Text("B1", "instant"))
                + _Row(
                    2,
                    """<c r="A2" t="d"><v>2026-01-15T00:00:00</v></c>""",
                    """<c r="B2" t="d"><v>2026-01-15T08:30:00</v></c>"""
                )
        );

        var (values, _) = await _ReadAsync(workbook);

        values.Should().ContainSingle().Which.Should().Equal("2026-01-15", "2026-01-15T08:30:00.0000000");
    }

    [Fact]
    public async Task should_reject_a_date_typed_cell_that_overflows_the_calendar()
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Text("A1", "instant")) + _Row(2, """<c r="A2" t="d"><v>9999-12-31T23:59:59.9999999</v></c>""")
        );

        var act = async () => await _ReadAsync(workbook);

        await act.Should().ThrowAsync<TabularException>();
    }

    [Fact]
    public async Task should_keep_the_utc_marker_of_a_date_typed_cell_at_midnight()
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Text("A1", "instant")) + _Row(2, """<c r="A2" t="d"><v>2026-01-15T00:00:00Z</v></c>""")
        );

        var (values, _) = await _ReadAsync(workbook);

        values.Should().ContainSingle().Which.Should().Equal("2026-01-15T00:00:00.0000000Z");
    }

    [Theory]
    [InlineData("#NULL!", "#NULL!")]
    [InlineData("#DIV/0!", "#DIV/0!")]
    [InlineData("#VALUE!", "#VALUE!")]
    [InlineData("#REF!", "#REF!")]
    [InlineData("#NAME?", "#NAME?")]
    [InlineData("#NUM!", "#NUM!")]
    [InlineData("#N/A", "#N/A")]
    [InlineData("#SPILL!", null)]
    [InlineData("#GETTING_DATA", null)]
    public async Task should_report_a_formula_error_cell_as_a_cell_error_with_no_value(
        string token,
        string? expectedRawValue
    )
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Text("A1", "name"), _Text("B1", "total")) + _Row(2, _Text("A2", "#N/A"), _Error("B2", token))
        );

        var (values, errors) = await _ReadAsync(workbook, new TabularReadOptions { IncludeCellValues = true });
        var (_, withheld) = await _ReadAsync(workbook);

        // The text "#N/A" that a user typed is a value; only a formula error is an error.
        values.Should().ContainSingle().Which.Should().Equal("#N/A", null);
        var error = errors.Should().ContainSingle().Which;
        error.RowNumber.Should().Be(2);
        error.Column.Should().Be("total");
        error.Code.Should().Be(TabularErrors.Codes.TabularFormulaError);
        error.Message.Should().Be(TabularErrors.TabularFormulaError(2).Message).And.Contain("2");
        error.RawValue.Should().Be(expectedRawValue);
        withheld.Should().ContainSingle().Which.RawValue.Should().BeNull();
    }

    [Theory]
    [InlineData(100, new[] { "A2", "B2", "A3", "B3", "A4", "B4" })]
    // The budget is checked when a row starts, so the row that crosses it still lists all of its cells.
    [InlineData(1, new[] { "A2", "B2", "A3", "A4" })]
    [InlineData(2, new[] { "A2", "B2", "A3", "A4" })]
    public async Task should_list_only_the_first_error_cell_of_a_row_once_the_budget_is_spent(
        int budget,
        string[] expectedCells
    )
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Text("A1", "a"), _Text("B1", "b"))
                + _Row(2, _Error("A2", "#N/A"), _Error("B2", "#N/A"))
                + _Row(3, _Error("A3", "#N/A"), _Error("B3", "#N/A"))
                + _Row(4, _Error("A4", "#N/A"), _Error("B4", "#N/A"))
        );
        var (reader, _) = _CreateServices();
        // The documented default, which every other case here overrides.
        ((TabularReader)reader).DetailedFormulaErrorBudget.Should().Be(100_000);
        ((TabularReader)reader).DetailedFormulaErrorBudget = budget;
        await using var stream = new MemoryStream(workbook);
        await using var rows = await reader.OpenAsync(stream, TabularFormat.Xlsx, cancellationToken: AbortToken);

        var values = new List<IReadOnlyList<string?>>();
        await foreach (var row in rows.ReadRowsAsync(AbortToken))
        {
            values.Add(row.Values);
        }

        rows.Errors.Select(static e => $"{e.Column!.ToUpperInvariant()}{e.RowNumber}").Should().Equal(expectedCells);
        values.Should().HaveCount(3).And.OnlyContain(static v => v[0] == null && v[1] == null);
    }

    [Fact]
    public async Task should_keep_rows_that_hold_only_errors_and_name_synthetic_columns_from_the_first_row()
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Error("A1", "#REF!"), _Error("B1", "#N/A")) + _Row(2, _Error("B2", "#N/A"))
        );

        var (values, errors) = await _ReadAsync(
            workbook,
            new TabularReadOptions { HasHeaderRow = false, SkipEmptyRows = true }
        );

        values.Should().HaveCount(2);
        errors
            .Select(static e => (e.RowNumber, e.Column))
            .Should()
            .Equal((1, "Column1"), (1, "Column2"), (2, "Column2"));
    }

    [Fact]
    public async Task should_read_a_header_error_cell_as_an_empty_header_and_name_no_column_under_it()
    {
        var workbook = _BuildWorkbook(
            _Row(1, _Error("A1", "#REF!"), _Text("B1", "total")) + _Row(2, _Error("A2", "#N/A"), _Text("B2", "1"))
        );
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream(workbook);
        await using var rows = await reader.OpenAsync(stream, TabularFormat.Xlsx, cancellationToken: AbortToken);

        await foreach (var _ in rows.ReadRowsAsync(AbortToken)) { }

        rows.Headers.Should().Equal("", "total");
        rows.Errors.Should().ContainSingle().Which.Column.Should().BeNull();
    }

    private async Task<(List<IReadOnlyList<string?>> Values, IReadOnlyList<TabularRowError> Errors)> _ReadAsync(
        byte[] workbook,
        TabularReadOptions? options = null
    )
    {
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream(workbook);
        await using var rows = await reader.OpenAsync(stream, TabularFormat.Xlsx, options, AbortToken);

        var values = new List<IReadOnlyList<string?>>();
        await foreach (var row in rows.ReadRowsAsync(AbortToken))
        {
            values.Add(row.Values);
        }

        return (values, rows.Errors);
    }

    private static string _Row(int number, params string[] cells) =>
        $"""<row r="{number}">{string.Concat(cells)}</row>""";

    private static string _Text(string reference, string value) =>
        $"""<c r="{reference}" t="inlineStr"><is><t>{value}</t></is></c>""";

    private static string _Error(string reference, string token) =>
        $"""<c r="{reference}" t="e"><f>A99</f><v>{token}</v></c>""";

    // Hand-written parts: the framework writer emits neither formula errors nor the 1904 date system. Style 1 is the
    // built-in date format 14, and style 2 is the custom format.
    private static byte[] _BuildWorkbook(string sheetData, string numberFormat = "General", bool date1904 = false)
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006";
        const string officeDocument = "application/vnd.openxmlformats-officedocument.spreadsheetml";
        var escapedFormat = numberFormat.Replace("\"", "&quot;", StringComparison.Ordinal);
        var workbookProperties = date1904 ? """<workbookPr date1904="1"/>""" : "";

        (string Name, string Content)[] parts =
        [
            (
                "[Content_Types].xml",
                $"""<Types xmlns="{package}/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="{officeDocument}.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="{officeDocument}.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="{officeDocument}.styles+xml"/></Types>"""
            ),
            (
                "_rels/.rels",
                $"""<Relationships xmlns="{package}/relationships"><Relationship Id="rId1" Type="{relationships}/officeDocument" Target="xl/workbook.xml"/></Relationships>"""
            ),
            (
                "xl/workbook.xml",
                $"""<workbook xmlns="{main}" xmlns:r="{relationships}">{workbookProperties}<sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets></workbook>"""
            ),
            (
                "xl/_rels/workbook.xml.rels",
                $"""<Relationships xmlns="{package}/relationships"><Relationship Id="rId1" Type="{relationships}/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="{relationships}/styles" Target="styles.xml"/></Relationships>"""
            ),
            (
                "xl/styles.xml",
                $"""<styleSheet xmlns="{main}"><numFmts count="1"><numFmt numFmtId="164" formatCode="{escapedFormat}"/></numFmts><cellXfs count="3"><xf numFmtId="0"/><xf numFmtId="14"/><xf numFmtId="164"/></cellXfs></styleSheet>"""
            ),
            (
                "xl/worksheets/sheet1.xml",
                $"""<worksheet xmlns="{main}"><sheetData>{sheetData}</sheetData></worksheet>"""
            ),
        ];

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in parts)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return buffer.ToArray();
    }

    private static byte[] _ReplaceZipEntry(byte[] sourceZip, string entryName, string newContent)
    {
        using var input = new MemoryStream(sourceZip);
        using var output = new MemoryStream();
        using (var src = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true))
        using (var dst = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in src.Entries)
            {
                var copy = dst.CreateEntry(entry.FullName);
                using var destStream = copy.Open();
                if (string.Equals(entry.FullName, entryName, StringComparison.OrdinalIgnoreCase))
                {
                    var bytes = Encoding.UTF8.GetBytes(newContent);
                    destStream.Write(bytes, 0, bytes.Length);
                }
                else
                {
                    using var srcStream = entry.Open();
                    srcStream.CopyTo(destStream);
                }
            }
        }

        return output.ToArray();
    }

    [Fact]
    public async Task should_refuse_zip_bomb_exceeding_limits_and_parse_same_file_under_raised_budget()
    {
        var (reader, writer) = _CreateServices();

        TabularColumn[] columns = [new() { Key = "payload", Header = "Payload" }];
        // Highly compressible repeated text creates a high compression ratio and large uncompressed size.
        var bigString = new string('A', 20_000);
        IReadOnlyList<TabularCellValue>[] rows =
        [
            .. Enumerable.Range(0, 20).Select(_ => (IReadOnlyList<TabularCellValue>)[bigString]),
        ];

        await using var xlsx = new MemoryStream();
        await writer.WriteAsync(xlsx, TabularFormat.Xlsx, columns, rows, cancellationToken: AbortToken);

        // Tight uncompressed budget refuses before Sylvan parses.
        xlsx.Position = 0;
        var actTightSize = () =>
            reader
                .OpenAsync(
                    xlsx,
                    TabularFormat.Xlsx,
                    new TabularReadOptions
                    {
                        Limits = new TabularLimitsOptions
                        {
                            Zip = new TabularZipLimitsOptions { MaxUncompressedBytes = 50_000 },
                        },
                    },
                    AbortToken
                )
                .AsTask();
        var exSize = await actTightSize.Should().ThrowAsync<TabularException>();
        exSize.Which.Code.Should().Be(TabularErrors.Codes.TabularZipUncompressedLimitExceeded);

        // Tight compression ratio refuses before Sylvan parses.
        xlsx.Position = 0;
        var actTightRatio = () =>
            reader
                .OpenAsync(
                    xlsx,
                    TabularFormat.Xlsx,
                    new TabularReadOptions
                    {
                        Limits = new TabularLimitsOptions
                        {
                            Zip = new TabularZipLimitsOptions
                            {
                                MaxCompressionRatio = 5.0,
                                RatioThresholdBytes = 1_024,
                            },
                        },
                    },
                    AbortToken
                )
                .AsTask();
        var exRatio = await actTightRatio.Should().ThrowAsync<TabularException>();
        exRatio.Which.Code.Should().Be(TabularErrors.Codes.TabularZipRatioExceeded);
        exRatio.Which.Error.Params.Should().ContainKey("maxCompressionRatio").WhoseValue.Should().Be(5.0);

        // Tight entry count refuses before Sylvan parses.
        xlsx.Position = 0;
        var actTightEntries = () =>
            reader
                .OpenAsync(
                    xlsx,
                    TabularFormat.Xlsx,
                    new TabularReadOptions
                    {
                        Limits = new TabularLimitsOptions { Zip = new TabularZipLimitsOptions { MaxEntries = 2 } },
                    },
                    AbortToken
                )
                .AsTask();
        var exEntries = await actTightEntries.Should().ThrowAsync<TabularException>();
        exEntries.Which.Code.Should().Be(TabularErrors.Codes.TabularZipEntryLimitExceeded);

        // Negative control: same archive under a raised budget parses cleanly!
        xlsx.Position = 0;
        await using var okReader = await reader.OpenAsync(
            xlsx,
            TabularFormat.Xlsx,
            new TabularReadOptions
            {
                Limits = new TabularLimitsOptions
                {
                    Zip = new TabularZipLimitsOptions
                    {
                        MaxEntries = 100,
                        MaxUncompressedBytes = 50 * 1024 * 1024,
                        MaxCompressionRatio = 500.0,
                    },
                },
            },
            AbortToken
        );

        var count = 0;
        await foreach (var _ in okReader.ReadRowsAsync(AbortToken))
        {
            count++;
        }

        count.Should().Be(20);
    }

    [Fact]
    public async Task should_refuse_oversized_central_directory_before_counting_entries()
    {
        var (reader, _) = _CreateServices();

        // 100,000 empty entries make a central directory of about 5 MiB, over the 4 MiB default, with ZIP64 end records.
        await using var zip = new MemoryStream();
        await using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < 100_000; i++)
            {
                archive.CreateEntry(i.ToString("D6", CultureInfo.InvariantCulture), CompressionLevel.NoCompression);
            }
        }

        var act = () => reader.OpenAsync(zip, TabularFormat.Xlsx, cancellationToken: AbortToken).AsTask();

        // The entry-count code here would mean every entry was materialized first.
        var ex = await act.Should().ThrowAsync<TabularException>();
        ex.Which.Code.Should().Be("g:tabular_zip_central_directory_limit_exceeded");
    }

    [Fact]
    public async Task should_reject_legacy_xls_invalid_archive_and_missing_sheet()
    {
        var (reader, writer) = _CreateServices();

        // Legacy .xls OLE2 magic
        byte[] xlsMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x00, 0x00];
        await using (var s = new MemoryStream(xlsMagic))
        {
            var act = () => reader.OpenAsync(s, TabularFormat.Xlsx, cancellationToken: AbortToken).AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularUnsupportedFormat);
        }

        // Plain non-zip text
        await using (var s = new MemoryStream(Encoding.UTF8.GetBytes("not a zip")))
        {
            var act = () => reader.OpenAsync(s, TabularFormat.Xlsx, cancellationToken: AbortToken).AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularInvalidArchive);
        }

        // Central directory that disagrees with its end record
        await using (var s = new MemoryStream())
        {
            await writer.WriteAsync(
                s,
                TabularFormat.Xlsx,
                [new TabularColumn { Key = "a" }],
                [
                    [1],
                ],
                cancellationToken: AbortToken
            );
            var bytes = s.GetBuffer().AsSpan(0, (int)s.Length);
            // The writer emits no archive comment, so the two entry counts sit at fixed offsets from the end.
            bytes[^14]++;
            bytes[^12]++;
            s.Position = 0;

            var act = () => reader.OpenAsync(s, TabularFormat.Xlsx, cancellationToken: AbortToken).AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularInvalidArchive);
        }

        // Missing worksheet
        await using var xlsx = new MemoryStream();
        await writer.WriteAsync(
            xlsx,
            TabularFormat.Xlsx,
            [new TabularColumn { Key = "a" }],
            [
                [1],
            ],
            cancellationToken: AbortToken
        );
        xlsx.Position = 0;

        var actMissing = () =>
            reader
                .OpenAsync(xlsx, TabularFormat.Xlsx, new TabularReadOptions { SheetName = "NoSuchSheet" }, AbortToken)
                .AsTask();
        var exMissing = await actMissing.Should().ThrowAsync<TabularException>();
        exMissing.Which.Code.Should().Be(TabularErrors.Codes.TabularSheetNotFound);
    }

    [Fact]
    public async Task should_stream_100k_rows_to_xlsx_with_flat_live_memory()
    {
        var (reader, writer) = _CreateServices();

        TabularColumn[] columns =
        [
            new() { Key = "id", Header = "Id" },
            new() { Key = "date", Header = "Date" },
            new() { Key = "amount", Header = "Amount" },
        ];

        const int totalRows = 100_000;
        var baseDate = new DateOnly(2026, 1, 1);

        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> generateRows(DateOnly start, int count)
        {
            var row = new TabularCellValue[3];
            for (var i = 1; i <= count; i++)
            {
                row[0] = i;
                row[1] = start.AddDays(i % 365);
                row[2] = Math.Round(i * 1.25m, 2, MidpointRounding.AwayFromZero);
                yield return row;
            }

            await Task.CompletedTask;
        }

        var tempFile = Path.Combine(Path.GetTempPath(), $"headless-tabular-100k-{Guid.NewGuid():N}.xlsx");
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var beforeBytes = GC.GetTotalMemory(forceFullCollection: true);

            await using (
                var fs = new FileStream(
                    tempFile,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    65_536,
                    FileOptions.Asynchronous
                )
            )
            await using (var nonSeekable = new NonSeekableStream(fs))
            {
                await writer.WriteAsync(
                    nonSeekable,
                    TabularFormat.Xlsx,
                    columns,
                    generateRows(baseDate, totalRows),
                    new TabularWriteOptions
                    {
                        Sheet = new TabularSheetOptions
                        {
                            SheetName = "Bulk",
                            RightToLeft = true,
                            DateFormat = "yyyy-mm-dd",
                            DecimalFormat = "0.00",
                        },
                    },
                    AbortToken
                );
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var afterBytes = GC.GetTotalMemory(forceFullCollection: true);

            // Live managed heap growth should remain flat (well under 16 MiB for 100k rows since nothing is buffered).
            (afterBytes - beforeBytes).Should().BeLessThan(16 * 1024 * 1024);

            // Verify all 100,000 rows read back cleanly.
            await using var readStream = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            await using var rowReader = await reader.OpenAsync(
                readStream,
                TabularFormat.Xlsx,
                new TabularReadOptions
                {
                    Limits = new TabularLimitsOptions
                    {
                        MaxRows = 150_000,
                        Zip = new TabularZipLimitsOptions { MaxCompressionRatio = 200.0 },
                    },
                },
                AbortToken
            );

            var readCount = 0;
            await foreach (var _ in rowReader.ReadRowsAsync(AbortToken))
            {
                readCount++;
            }

            readCount.Should().Be(totalRows);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task should_write_xlsx_to_async_only_non_seekable_stream_without_synchronous_io()
    {
        var (reader, writer) = _CreateServices();
        TabularColumn[] columns = [new() { Key = "a", Header = "A" }];
        IReadOnlyList<TabularCellValue>[] rows =
        [
            ["hello"],
        ];

        // 1. IEnumerable overload
        await using (var raw = new MemoryStream())
        await using (var asyncOnly = new AsyncOnlyNonSeekableStream(raw))
        {
            await writer.WriteAsync(asyncOnly, TabularFormat.Xlsx, columns, rows, cancellationToken: AbortToken);
            raw.Position = 0;
            using var doc = SpreadsheetDocument.Open(raw, isEditable: false);
            new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc, AbortToken).Should().BeEmpty();
        }

        // 2. IAsyncEnumerable overload
        await using (var raw = new MemoryStream())
        await using (var asyncOnly = new AsyncOnlyNonSeekableStream(raw))
        {
            await writer.WriteAsync(
                asyncOnly,
                TabularFormat.Xlsx,
                columns,
                rows.ToAsyncEnumerable(),
                cancellationToken: AbortToken
            );

            raw.Position = 0;
            await using var rowReader = await reader.OpenAsync(raw, TabularFormat.Xlsx, cancellationToken: AbortToken);
            var readBack = new List<TabularRow>();
            await foreach (var row in rowReader.ReadRowsAsync(AbortToken))
            {
                readBack.Add(row);
            }

            readBack.Should().ContainSingle();
            readBack[0].GetString("A").Should().Be("hello");
        }

        // 3. Mid-stream failure must propagate the primary exception instead of throwing a sync-IO error on dispose.
        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> failingRows()
        {
            yield return ["before"];
            await Task.Yield();
            throw new InvalidTimeZoneException("row source failed");
        }

        await using (var raw = new MemoryStream())
        await using (var asyncOnly = new AsyncOnlyNonSeekableStream(raw))
        {
            var act = () =>
                writer
                    .WriteAsync(asyncOnly, TabularFormat.Xlsx, columns, failingRows(), cancellationToken: AbortToken)
                    .AsTask();
            var ex = await act.Should().ThrowAsync<InvalidTimeZoneException>();
            ex.Which.Message.Should().Be("row source failed");

            // A cut-off file must not look like a complete one that holds fewer rows.
            raw.Position = 0;
            var open = () => new ZipArchive(raw, ZipArchiveMode.Read, leaveOpen: true);
            open.Should().Throw<InvalidDataException>();
        }
    }

    [Fact]
    public async Task should_round_trip_sheet_name_containing_xstring_escape_sequence()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular();
        await using var sp = services.BuildServiceProvider();
        var writer = sp.GetRequiredService<ITabularWriter>();
        var reader = sp.GetRequiredService<ITabularReader>();
        var workbookReader = sp.GetRequiredService<ITabularWorkbookReader>();

        const string sheetName = "Q1_x0041_";
        await using var xlsx = new MemoryStream();
        await writer.WriteAsync(
            xlsx,
            TabularFormat.Xlsx,
            [new TabularColumn { Key = "k", Header = "Key" }],
            [
                ["val"],
            ],
            new TabularWriteOptions { Sheet = new TabularSheetOptions { SheetName = sheetName } },
            AbortToken
        );

        // Raw workbook.xml must encode _x0041_ as _x005F_x0041_ so Excel preserves the literal tab name.
        xlsx.Position = 0;
        using (var zip = new ZipArchive(xlsx, ZipArchiveMode.Read, leaveOpen: true))
        {
            await using var wbStream = await zip.GetEntry("xl/workbook.xml")!.OpenAsync(AbortToken);
            using var sr = new StreamReader(wbStream, Encoding.UTF8);
            var wbXml = await sr.ReadToEndAsync(AbortToken);
            wbXml.Should().Contain("name=\"Q1_x005F_x0041_\"");
        }

        // ITabularWorkbookReader exposes decoded WorksheetNames and opens by logical name.
        xlsx.Position = 0;
        await using (var session = await workbookReader.OpenAsync(xlsx, cancellationToken: AbortToken))
        {
            session.WorksheetNames.Should().Equal(sheetName);
            session.TryGetWorksheetIndex(sheetName, out var index).Should().BeTrue();
            index.Should().Be(0);

            await using var sheetReader = await session.OpenWorksheetAsync(sheetName, cancellationToken: AbortToken);
            var rows = new List<TabularRow>();
            await foreach (var row in sheetReader.ReadRowsAsync(AbortToken))
            {
                rows.Add(row);
            }

            rows.Should().ContainSingle();
            rows[0].GetString("Key").Should().Be("val");
        }

        // ITabularReader opens by TabularReadOptions.SheetName using the logical name.
        xlsx.Position = 0;
        await using var directReader = await reader.OpenAsync(
            xlsx,
            TabularFormat.Xlsx,
            new TabularReadOptions { SheetName = sheetName },
            AbortToken
        );
        directReader.Headers.Should().Equal("Key");
    }

    [Theory]
    [InlineData("'Sales'")]
    [InlineData("'Q1")]
    [InlineData("Q1'")]
    [InlineData("'")]
    [InlineData("History")]
    [InlineData("history")]
    [InlineData("HISTORY")]
    [InlineData("Sales\0")]
    [InlineData("Sales\u000B")]
    public async Task should_reject_invalid_sheet_names_in_flat_xlsx_writer(string invalidSheetName)
    {
        var (_, writer) = _CreateServices();
        await using var xlsx = new MemoryStream();

        var act = () =>
            writer
                .WriteAsync(
                    xlsx,
                    TabularFormat.Xlsx,
                    [new TabularColumn { Key = "a" }],
                    [
                        ["1"],
                    ],
                    new TabularWriteOptions { Sheet = new TabularSheetOptions { SheetName = invalidSheetName } },
                    AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
        xlsx.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_unpaired_surrogate_sheet_name_and_allow_interior_apostrophe_in_flat_xlsx_writer()
    {
        var (reader, writer) = _CreateServices();

        await using (var bad = new MemoryStream())
        {
            var act = () =>
                writer
                    .WriteAsync(
                        bad,
                        TabularFormat.Xlsx,
                        [new TabularColumn { Key = "a" }],
                        [
                            ["1"],
                        ],
                        new TabularWriteOptions { Sheet = new TabularSheetOptions { SheetName = "Sales" + '\uD800' } },
                        AbortToken
                    )
                    .AsTask();

            await act.Should().ThrowAsync<ArgumentException>();
            bad.Length.Should().Be(0);
        }

        await using var ok = new MemoryStream();
        await writer.WriteAsync(
            ok,
            TabularFormat.Xlsx,
            [new TabularColumn { Key = "a" }],
            [
                ["1"],
            ],
            new TabularWriteOptions { Sheet = new TabularSheetOptions { SheetName = "Q1'26" } },
            AbortToken
        );

        ok.Position = 0;
        await using var rowReader = await reader.OpenAsync(
            ok,
            TabularFormat.Xlsx,
            new TabularReadOptions { SheetName = "Q1'26" },
            AbortToken
        );
        rowReader.Headers.Should().Equal("a");
    }

    [Fact]
    public async Task should_write_pre_1900_dates_as_iso8601_text_and_keep_1900_boundary_serials_in_flat_xlsx_writer()
    {
        var (reader, writer) = _CreateServices();

        TabularColumn[] columns =
        [
            new() { Key = "d", Header = "DateOnly" },
            new() { Key = "dt", Header = "DateTime" },
            new() { Key = "dto", Header = "DateTimeOffset" },
        ];

        IReadOnlyList<TabularCellValue>[] rows =
        [
            [DateOnly.MinValue, DateTime.MinValue, DateTimeOffset.MinValue],
            [
                new DateOnly(50, 1, 1),
                new DateTime(50, 1, 1, 12, 30, 0),
                new DateTimeOffset(50, 1, 1, 12, 30, 0, TimeSpan.Zero),
            ],
            [
                new DateOnly(1899, 12, 31),
                new DateTime(1899, 12, 31, 23, 59, 59),
                new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.FromHours(2)),
            ],
            [
                new DateOnly(1900, 1, 1),
                new DateTime(1900, 2, 28, 0, 0, 0),
                new DateTimeOffset(1900, 3, 1, 0, 0, 0, TimeSpan.Zero),
            ],
        ];

        await using var xlsx = new MemoryStream();
        await writer.WriteAsync(xlsx, TabularFormat.Xlsx, columns, rows, cancellationToken: AbortToken);

        xlsx.Position = 0;
        using (var doc = SpreadsheetDocument.Open(xlsx, isEditable: false))
        {
            new OpenXmlValidator(FileFormatVersions.Office2019).Validate(doc, AbortToken).Should().BeEmpty();

            var worksheet = doc.WorkbookPart!.WorksheetParts.Single().Worksheet!;
            var cells = worksheet
                .Descendants<DocumentFormat.OpenXml.Spreadsheet.Cell>()
                .ToDictionary(c => c.CellReference!.Value!, StringComparer.Ordinal);

            // Row 2: MinValue dates -> inlineStr ISO 8601 (never negative serial -1)
            cells["A2"].DataType!.Value.Should().Be(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString);
            cells["A2"].InlineString!.Text!.Text.Should().Be("0001-01-01");
            cells["B2"].DataType!.Value.Should().Be(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString);
            cells["B2"]
                .InlineString!.Text!.Text.Should()
                .Be(DateTime.MinValue.ToString("O", CultureInfo.InvariantCulture));
            cells["C2"].DataType!.Value.Should().Be(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString);
            cells["C2"]
                .InlineString!.Text!.Text.Should()
                .Be(DateTimeOffset.MinValue.ToString("O", CultureInfo.InvariantCulture));

            // Row 3: Year 0050 -> inlineStr ISO 8601 (no OverflowException)
            cells["A3"].DataType!.Value.Should().Be(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString);
            cells["A3"].InlineString!.Text!.Text.Should().Be("0050-01-01");
            cells["B3"].DataType!.Value.Should().Be(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString);
            cells["B3"].InlineString!.Text!.Text.Should().Be("0050-01-01T12:30:00.0000000");

            // Row 4: 1899-12-31 and 1900-01-01+02:00 (UTC 1899-12-31T22:00Z) -> inlineStr ISO 8601 (never 0.x serial)
            cells["A4"].DataType!.Value.Should().Be(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString);
            cells["A4"].InlineString!.Text!.Text.Should().Be("1899-12-31");
            cells["B4"].DataType!.Value.Should().Be(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString);
            cells["B4"].InlineString!.Text!.Text.Should().Be("1899-12-31T23:59:59.0000000");
            cells["C4"].DataType!.Value.Should().Be(DocumentFormat.OpenXml.Spreadsheet.CellValues.InlineString);
            cells["C4"].InlineString!.Text!.Text.Should().Be("1900-01-01T00:00:00.0000000+02:00");

            // Row 5: 1900-01-01 (serial 1), 1900-02-28 (serial 59), 1900-03-01 (serial 61) -> numeric Excel serials
            cells["A5"].DataType.Should().BeNull();
            double.Parse(cells["A5"].CellValue!.Text, CultureInfo.InvariantCulture).Should().Be(1.0);
            cells["B5"].DataType.Should().BeNull();
            double.Parse(cells["B5"].CellValue!.Text, CultureInfo.InvariantCulture).Should().Be(59.0);
            cells["C5"].DataType.Should().BeNull();
            double.Parse(cells["C5"].CellValue!.Text, CultureInfo.InvariantCulture).Should().Be(61.0);
        }

        // Round-trip read back confirms no error and expected text for pre-1900 rows.
        xlsx.Position = 0;
        await using var rowReader = await reader.OpenAsync(xlsx, TabularFormat.Xlsx, cancellationToken: AbortToken);
        var readBack = new List<TabularRow>();
        await foreach (var row in rowReader.ReadRowsAsync(AbortToken))
        {
            readBack.Add(row);
        }

        readBack.Should().HaveCount(4);
        readBack[0].GetString("DateOnly").Should().Be("0001-01-01");
        readBack[1].GetString("DateOnly").Should().Be("0050-01-01");
        readBack[2].GetString("DateOnly").Should().Be("1899-12-31");
    }

    [Fact]
    public async Task should_reject_excel_column_and_row_limits_before_writing_bytes_in_flat_xlsx_writer()
    {
        var (_, writer) = _CreateServices();

        // 1. Exceeding Excel's 16,384-column limit fails up front before writing any bytes.
        var tooManyColumns = Enumerable.Range(0, 16_385).Select(i => new TabularColumn { Key = $"c{i}" }).ToArray();

        await using (var ms = new MemoryStream())
        {
            var act = () =>
                writer.WriteAsync(ms, TabularFormat.Xlsx, tooManyColumns, [], cancellationToken: AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
            ms.Length.Should().Be(0);
        }

        await using (var ms = new MemoryStream())
        {
            var act = () =>
                writer
                    .WriteAsync(
                        ms,
                        TabularFormat.Xlsx,
                        tooManyColumns,
                        Array.Empty<IReadOnlyList<TabularCellValue>>().ToAsyncEnumerable(),
                        cancellationToken: AbortToken
                    )
                    .AsTask();
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
            ms.Length.Should().Be(0);
        }

        // 2. Exceeding 16,384 cells in a headerless row fails with ArgumentOutOfRangeException.
        var wideRow = Enumerable.Repeat<TabularCellValue>("x", 16_385).ToArray();
        await using (var ms = new MemoryStream())
        {
            var act = () =>
                writer
                    .WriteAsync(
                        ms,
                        TabularFormat.Xlsx,
                        [],
                        [wideRow],
                        new TabularWriteOptions { IncludeHeader = false },
                        AbortToken
                    )
                    .AsTask();
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }

        // 3. Known-count row collection exceeding 1,048,576 rows (with header) fails up front before writing any bytes.
        var tooManyRows = Enumerable.Repeat<IReadOnlyList<TabularCellValue>>(["v"], 1_048_576).ToArray();
        await using (var ms = new MemoryStream())
        {
            var act = () =>
                writer
                    .WriteAsync(
                        ms,
                        TabularFormat.Xlsx,
                        [new TabularColumn { Key = "a" }],
                        tooManyRows,
                        new TabularWriteOptions { IncludeHeader = true },
                        AbortToken
                    )
                    .AsTask();
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
            ms.Length.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(0.004)]
    [InlineData(255.01)]
    public async Task should_reject_a_column_width_excel_does_not_accept_up_front_in_flat_xlsx_writer(double badWidth)
    {
        var (_, writer) = _CreateServices();
        TabularColumn[] columns = [new() { Key = "a", Width = badWidth }];

        await using var ms = new MemoryStream();
        var act = () =>
            writer
                .WriteAsync(
                    ms,
                    TabularFormat.Xlsx,
                    columns,
                    [
                        ["x"],
                    ],
                    cancellationToken: AbortToken
                )
                .AsTask();

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        ms.Length.Should().Be(0);
    }
}

/// <summary>Non-seekable stream that rejects synchronous writes/flushes, matching Kestrel's default HttpResponse.Body.</summary>
internal sealed class AsyncOnlyNonSeekableStream(Stream inner) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => throw new InvalidOperationException("Synchronous Flush is disallowed.");

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) =>
        throw new InvalidOperationException("Synchronous Write is disallowed.");

    public override void Write(ReadOnlySpan<byte> buffer) =>
        throw new InvalidOperationException("Synchronous Write is disallowed.");

    public override void WriteByte(byte value) =>
        throw new InvalidOperationException("Synchronous WriteByte is disallowed.");

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);
}
