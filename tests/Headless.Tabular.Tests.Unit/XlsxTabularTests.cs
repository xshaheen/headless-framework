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
}
