// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using AwesomeAssertions;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml.Validation;
using Headless.IO;
using Headless.Tabular;
using Headless.Tabular.Guards;
using Headless.Tabular.Xlsx;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Tests;

public sealed class XlsxWorkbookTests : TestBase
{
    private static ServiceProvider _BuildServices(Action<TabularOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular(configure);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task should_write_multi_sheet_template_workbook_passing_openxml_validator_and_round_tripping_single_open()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        var workbookReader = sp.GetRequiredService<ITabularWorkbookReader>();

        var bannerStyle = new XlsxCellStyle
        {
            Bold = true,
            FontSize = 13,
            FontColorHex = "#FFFFFF",
            FillColorHex = "#1F4E78",
            HorizontalAlignment = XlsxHorizontalAlignment.Center,
            VerticalAlignment = XlsxVerticalAlignment.Center,
        };

        var headerStyle = new XlsxCellStyle
        {
            Bold = true,
            FontColorHex = "1F4E78",
            FillColorHex = "D9E1F2",
            WrapText = true,
            ThinBorder = true,
            HorizontalAlignment = XlsxHorizontalAlignment.Center,
            VerticalAlignment = XlsxVerticalAlignment.Center,
        };

        var instructionsStyle = new XlsxCellStyle { WrapText = true, VerticalAlignment = XlsxVerticalAlignment.Top };

        var doc = new XlsxWorkbookDocument
        {
            DefinedNames =
            [
                new XlsxDefinedName { Name = "Categories", Formula = "'_lists'!$A$2:$A$4" },
                new XlsxDefinedName
                {
                    Name = "MetaVersion",
                    Formula = "'_meta'!$B$2",
                    Hidden = true,
                },
            ],
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    RightToLeft = true,
                    FreezeRows = 2,
                    AutoFitColumns = true,
                    Columns =
                    [
                        new XlsxColumnDefinition { MinWidth = 10, MaxWidth = 40 },
                        new XlsxColumnDefinition { Width = 18 },
                        new XlsxColumnDefinition { NumberFormat = "#,##0.00" },
                        new XlsxColumnDefinition { NumberFormat = "0" },
                        new XlsxColumnDefinition { NumberFormat = "#,##0.00" },
                    ],
                    MergedCells = [new XlsxMergedRange(1, 1, 1, 5)],
                    DataValidations =
                    [
                        new XlsxDataValidation
                        {
                            Sqref = "B3:B500",
                            Formula1 = "=Categories",
                            AllowBlank = false,
                            ErrorTitle = "Invalid category",
                            ErrorMessage = "Choose a value from the dropdown list.",
                            PromptTitle = "Category",
                            PromptMessage = "Select a valid category.",
                        },
                    ],
                    Rows =
                    [
                        new XlsxRowDefinition
                        {
                            Height = 28,
                            RowStyle = bannerStyle,
                            Cells =
                            [
                                new XlsxCellDefinition { Value = "Grouped Template Banner" },
                                new XlsxCellDefinition(),
                                new XlsxCellDefinition(),
                                new XlsxCellDefinition(),
                                new XlsxCellDefinition(),
                            ],
                        },
                        XlsxRowDefinition.FromValues(
                            ["Name", "Category", "UnitPrice", "Qty", "LineTotal"],
                            rowStyle: headerStyle,
                            height: 22
                        ),
                        // Row 3: real data with an explicit opt-in formula in E3 and formula-like plain text in A3
                        XlsxRowDefinition.FromValues([
                            "=1+1",
                            "Hardware",
                            12.50m,
                            4,
                            TabularCellValue.Formula("=C3*D3"),
                        ]),
                        // Row 4: intentionally blank row
                        new XlsxRowDefinition { Cells = [] },
                        // Row 5: Arabic text with harakat diacritics (auto-fit ignores combining marks)
                        XlsxRowDefinition.FromValues([
                            "مُحَمَّدٌ العَرَبِيُّ",
                            "Software",
                            99.95m,
                            2,
                            TabularCellValue.Formula("C5*D5"),
                        ]),
                    ],
                },
                new XlsxWorksheetDefinition
                {
                    Name = "_lists",
                    Visibility = XlsxWorksheetVisibility.Hidden,
                    Rows =
                    [
                        XlsxRowDefinition.FromValues(["Category"]),
                        XlsxRowDefinition.FromValues(["Hardware"]),
                        XlsxRowDefinition.FromValues(["Software"]),
                        XlsxRowDefinition.FromValues(["Services"]),
                    ],
                },
                new XlsxWorksheetDefinition
                {
                    Name = "_meta",
                    Visibility = XlsxWorksheetVisibility.VeryHidden,
                    Rows =
                    [
                        XlsxRowDefinition.FromValues(["Key", "Value"]),
                        XlsxRowDefinition.FromValues(["schema_version", "2"]),
                        XlsxRowDefinition.FromValues(["locale", "ar-EG"]),
                    ],
                },
                new XlsxWorksheetDefinition
                {
                    Name = "Instructions",
                    RightToLeft = true,
                    Columns = [new XlsxColumnDefinition { Width = 30 }],
                    Rows =
                    [
                        new XlsxRowDefinition
                        {
                            RowStyle = instructionsStyle,
                            Cells =
                            [
                                new XlsxCellDefinition
                                {
                                    Value =
                                        "السطر الأول من التعليمات الطويلة جداً التي تحتاج إلى التفاف تلقائي داخل الخلية\nالسطر الثاني من الإرشادات",
                                },
                            ],
                        },
                    ],
                },
            ],
        };

        await using var ms = new MemoryStream();
        await workbookWriter.WriteAsync(ms, doc, AbortToken);

        // 1. Validate OOXML schema strictly against Office2019 (0 errors).
        ms.Position = 0;
        using (var spreadsheet = SpreadsheetDocument.Open(ms, isEditable: false))
        {
            var validator = new OpenXmlValidator(FileFormatVersions.Office2019);
            var validationErrors = validator.Validate(spreadsheet, AbortToken).ToList();
            validationErrors.Should().BeEmpty();

            var sheets = spreadsheet.WorkbookPart!.Workbook!.Sheets!.Elements<Sheet>().ToList();
            sheets.Should().HaveCount(4);
            sheets[0].Name!.Value.Should().Be("Data");
            sheets[0].State.Should().BeNull();
            sheets[1].Name!.Value.Should().Be("_lists");
            sheets[1].State!.Value.Should().Be(SheetStateValues.Hidden);
            sheets[2].Name!.Value.Should().Be("_meta");
            sheets[2].State!.Value.Should().Be(SheetStateValues.VeryHidden);

            var definedNames = spreadsheet.WorkbookPart.Workbook!.DefinedNames!.Elements<DefinedName>().ToList();
            definedNames.Should().HaveCount(2);
            definedNames[0].Name!.Value.Should().Be("Categories");
            definedNames[0].Text.Should().Be("'_lists'!$A$2:$A$4");
            definedNames[1].Hidden!.Value.Should().BeTrue();

            // Inspect Data worksheet XML features directly.
            var dataPart = (WorksheetPart)spreadsheet.WorkbookPart.GetPartById(sheets[0].Id!.Value!);
            var worksheet = dataPart.Worksheet!;
            worksheet.GetFirstChild<SheetViews>()!.GetFirstChild<SheetView>()!.RightToLeft!.Value.Should().BeTrue();
            worksheet.GetFirstChild<MergeCells>()!.Elements<MergeCell>().Single().Reference!.Value.Should().Be("A1:E1");

            var dv = worksheet.GetFirstChild<DataValidations>()!.Elements<DataValidation>().Single();
            dv.Type!.Value.Should().Be(DataValidationValues.List);
            dv.Formula1!.Text.Should().Be("Categories");

            // Plain text "=1+1" in A3 MUST stay inlineStr (no <f>, no leading apostrophe).
            var a3 = worksheet
                .Descendants<Cell>()
                .Single(c => string.Equals(c.CellReference?.Value, "A3", StringComparison.Ordinal));
            a3.DataType!.Value.Should().Be(CellValues.InlineString);
            a3.CellFormula.Should().BeNull();
            a3.InlineString!.Text!.Text.Should().Be("=1+1");

            // Explicit formula in E3 MUST write <f>C3*D3</f> without leading '='.
            var e3 = worksheet
                .Descendants<Cell>()
                .Single(c => string.Equals(c.CellReference?.Value, "E3", StringComparison.Ordinal));
            e3.CellFormula.Should().NotBeNull();
            e3.CellFormula!.Text.Should().Be("C3*D3");

            // Wrapped instruction row auto-estimated its height.
            var instrPart = (WorksheetPart)spreadsheet.WorkbookPart.GetPartById(sheets[3].Id!.Value!);
            var instrRow = instrPart.Worksheet!.Descendants<Row>().First();
            instrRow.CustomHeight!.Value.Should().BeTrue();
            instrRow.Height!.Value.Should().BeGreaterThan(30);
        }

        // 2. Round-trip through ITabularWorkbookReader in a SINGLE open without re-opening or re-buffering.
        ms.Position = 0;
        await using var session = await workbookReader.OpenAsync(ms, cancellationToken: AbortToken);
        session.WorksheetNames.Should().Equal("Data", "_lists", "_meta", "Instructions");
        session.TryGetWorksheetIndex("_meta", out var metaIdx).Should().BeTrue();
        metaIdx.Should().Be(2);

        // Read hidden _meta sheet first.
        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var metaReader = await session.OpenWorksheetAsync("_meta", cancellationToken: AbortToken))
        {
            metaReader.Headers.Should().Equal("Key", "Value");
            await foreach (var row in metaReader.ReadRowsAsync(AbortToken))
            {
                meta[row.GetString("Key")!] = row.GetString("Value")!;
            }
        }

        meta["schema_version"].Should().Be("2");
        meta["locale"].Should().Be("ar-EG");

        // Now read main Data sheet on the SAME session: banner on row 1, headers on row 2, data on row 3+, blank row 4 skipped.
        var dataRows = new List<TabularRow>();
        await using (
            var dataReader = await session.OpenWorksheetAsync(
                "Data",
                new TabularReadOptions
                {
                    HeaderRowIndex = 2,
                    StartRow = 3,
                    SkipEmptyRows = true,
                },
                AbortToken
            )
        )
        {
            dataReader.Headers.Should().Equal("Name", "Category", "UnitPrice", "Qty", "LineTotal");
            await foreach (var row in dataReader.ReadRowsAsync(AbortToken))
            {
                dataRows.Add(row);
            }
        }

        // Exact 1-based Excel row numbers must match row 3 and row 5 (skipping blank row 4).
        dataRows.Should().HaveCount(2);
        dataRows[0].RowNumber.Should().Be(3);
        dataRows[0].GetString("Name").Should().Be("=1+1");
        dataRows[0].GetString("Category").Should().Be("Hardware");
        dataRows[0].GetString("UnitPrice").Should().Be("12.5");

        dataRows[1].RowNumber.Should().Be(5);
        dataRows[1].GetString("Name").Should().Be("مُحَمَّدٌ العَرَبِيُّ");
        dataRows[1].GetString("Category").Should().Be("Software");
        dataRows[1].GetString("UnitPrice").Should().Be("99.95");
    }

    [Fact]
    public async Task should_escape_ooxml_xstring_sequences_in_workbook_writer_without_corrupting_formulas()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        var workbookReader = sp.GetRequiredService<ITabularWorkbookReader>();

        var doc = new XlsxWorkbookDocument
        {
            DefinedNames = [new XlsxDefinedName { Name = "List_x0041_Items", Formula = "'Data'!$A$2:$A$2" }],
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    DataValidations =
                    [
                        new XlsxDataValidation
                        {
                            Sqref = "A2:A2",
                            Formula1 = "=List_x0041_Items",
                            ErrorTitle = "err_x0041_title",
                            ErrorMessage = "err_x0020_msg",
                            PromptTitle = "prm_x0041_title",
                            PromptMessage = "prm_x0020_msg",
                        },
                    ],
                    Rows =
                    [
                        XlsxRowDefinition.FromValues(["Code", "Formula", "Price"]),
                        XlsxRowDefinition.FromValues([
                            "code_x0041_end",
                            TabularCellValue.Formula("SUM(a_x0041_b)"),
                            19.99d,
                        ]),
                    ],
                },
            ],
        };

        await using var ms = new MemoryStream();
        await workbookWriter.WriteAsync(ms, doc, AbortToken);

        ms.Position = 0;
        using (var spreadsheet = SpreadsheetDocument.Open(ms, isEditable: false))
        {
            var validator = new OpenXmlValidator(FileFormatVersions.Office2019);
            validator.Validate(spreadsheet, AbortToken).Should().BeEmpty();
        }

        ms.Position = 0;
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: true))
        {
            await using var wbStream = await zip.GetEntry("xl/workbook.xml")!.OpenAsync(AbortToken);
            using var wbSr = new StreamReader(wbStream, Encoding.UTF8);
            var wbXml = await wbSr.ReadToEndAsync(AbortToken);
            wbXml.Should().Contain("name=\"List_x005F_x0041_Items\"");

            await using var sheetStream = await zip.GetEntry("xl/worksheets/sheet1.xml")!.OpenAsync(AbortToken);
            using var sheetSr = new StreamReader(sheetStream, Encoding.UTF8);
            var sheetXml = await sheetSr.ReadToEndAsync(AbortToken);

            sheetXml.Should().Contain("<t>code_x005F_x0041_end</t>");
            sheetXml.Should().Contain("errorTitle=\"err_x005F_x0041_title\"");
            sheetXml.Should().Contain("error=\"err_x005F_x0020_msg\"");
            sheetXml.Should().Contain("promptTitle=\"prm_x005F_x0041_title\"");
            sheetXml.Should().Contain("prompt=\"prm_x005F_x0020_msg\"");
            sheetXml.Should().Contain("<formula1>List_x0041_Items</formula1>");
            sheetXml.Should().Contain("<f>SUM(a_x0041_b)</f>");
            sheetXml.Should().Contain("<v>19.99</v>");
            sheetXml.Should().NotContain("19.989999999999998");
        }

        ms.Position = 0;
        await using var session = await workbookReader.OpenAsync(ms, cancellationToken: AbortToken);
        await using var sheetReader = await session.OpenWorksheetAsync("Data", cancellationToken: AbortToken);
        var readBack = new List<TabularRow>();
        await foreach (var row in sheetReader.ReadRowsAsync(AbortToken))
        {
            readBack.Add(row);
        }

        readBack.Should().ContainSingle();
        readBack[0].GetString("Code").Should().Be("code_x0041_end");
        readBack[0].GetString("Price").Should().Be("19.99");
    }

    [Fact]
    public async Task should_stream_error_annotated_workbook_to_non_seekable_stream_with_per_row_fills()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        var validStyle = new XlsxCellStyle { FillColorHex = "E6F4EA", ThinBorder = true };
        var errorStyle = new XlsxCellStyle
        {
            FillColorHex = "FCE8E6",
            FontColorHex = "B31412",
            Bold = true,
            WrapText = true,
            ThinBorder = true,
        };

        static async IAsyncEnumerable<XlsxRowDefinition> streamRows(XlsxCellStyle valid, XlsxCellStyle error)
        {
            yield return XlsxRowDefinition.FromValues(
                ["Row", "Code", "Status", "Errors"],
                rowStyle: new XlsxCellStyle { Bold = true, FillColorHex = "E8EAED" }
            );
            yield return XlsxRowDefinition.FromValues([3, "SKU-1", "Valid", TabularCellValue.Empty], rowStyle: valid);
            yield return XlsxRowDefinition.FromValues(
                [4, "SKU-2", "Invalid", "Unit price must be positive.\nCategory is required."],
                rowStyle: error
            );
            await Task.CompletedTask;
        }

        var doc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "ValidationReport",
                    FreezeRows = 1,
                    Columns =
                    [
                        new XlsxColumnDefinition { Width = 10 },
                        new XlsxColumnDefinition { Width = 16 },
                        new XlsxColumnDefinition { Width = 14 },
                        new XlsxColumnDefinition { Width = 40 },
                    ],
                    AsyncRows = streamRows(validStyle, errorStyle),
                },
            ],
        };

        byte[] xlsxBytes;
        await using (var backing = new MemoryStream())
        await using (var nonSeekable = new NonSeekableStream(backing))
        {
            await workbookWriter.WriteAsync(nonSeekable, doc, AbortToken);
            xlsxBytes = backing.ToArray();
        }

        await using var ms = new MemoryStream(xlsxBytes);
        using var spreadsheet = SpreadsheetDocument.Open(ms, isEditable: false);
        var validator = new OpenXmlValidator(FileFormatVersions.Office2019);
        validator.Validate(spreadsheet, AbortToken).Should().BeEmpty();

        // Both valid and error fills (plus required none + gray125 + header fill) must be deduplicated in styles.xml.
        var fills = spreadsheet.WorkbookPart!.WorkbookStylesPart!.Stylesheet!.Fills!.Elements<Fill>().ToList();
        fills.Should().HaveCountGreaterThanOrEqualTo(5);
    }

    [Fact]
    public void should_ignore_unicode_combining_marks_when_measuring_column_display_width()
    {
        const string plainArabic = "محمد العربي";
        const string vocalizedArabic = "مُحَمَّدٌ العَرَبِيُّ";

        var plainWidth = XlsxWorkbookWriter.MeasureMaxLineDisplayWidth(plainArabic);
        var vocalizedWidth = XlsxWorkbookWriter.MeasureMaxLineDisplayWidth(vocalizedArabic);

        vocalizedWidth.Should().Be(plainWidth);
    }

    [Fact]
    public async Task should_reject_xlsx_with_forged_uncompressed_header_exceeding_actual_inflated_budget()
    {
        // Build a valid minimal .xlsx whose worksheet inflates to ~250 KB, then patch its Local File Header and
        // Central Directory uncompressed-size fields down to 64 bytes so a header-only check would miss it.
        var payloadBytes = Encoding.UTF8.GetBytes(
            "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><!-- "
                + new string('A', 250_000)
                + " --></sheetData></worksheet>"
        );

        byte[] forgedZipBytes;
        using (var raw = new MemoryStream())
        {
            using var zip = new ZipArchive(raw, ZipArchiveMode.Create, leaveOpen: true);
            await using (var ct = zip.CreateEntry("[Content_Types].xml").Open())
            {
                await ct.WriteAsync("<Types/>"u8.ToArray(), AbortToken);
            }

            await using (var ws = zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.SmallestSize).Open())
            {
                await ws.WriteAsync(payloadBytes, AbortToken);
            }

            zip.Dispose();
            forgedZipBytes = raw.ToArray();
        }

        // Forge uncompressed size (uint32 little-endian) of the 250 KB entry to 64 in both Local File Header and Central Directory.
        var trueSize = (uint)payloadBytes.Length;
        var patchedCount = 0;
        for (var i = 0; i <= forgedZipBytes.Length - 4; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(forgedZipBytes.AsSpan(i, 4)) == trueSize)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(forgedZipBytes.AsSpan(i, 4), 64u);
                patchedCount++;
            }
        }

        patchedCount.Should().BeGreaterThanOrEqualTo(2);

        await using var sp = _BuildServices();
        var workbookReader = sp.GetRequiredService<ITabularWorkbookReader>();

        var strictLimits = new TabularLimitsOptions
        {
            Zip = new TabularZipLimitsOptions
            {
                MaxUncompressedBytes = 100_000, // 100 KB cap; forged header claims 64 bytes, actual stream inflates to ~250 KB
                MaxCompressionRatio = 10_000, // Isolate inflated-byte cap from ratio cap
                RatioThresholdBytes = 10_000_000,
            },
        };

        await using var ms = new MemoryStream(forgedZipBytes);
        var act = async () =>
        {
            await using var _ = await workbookReader.OpenAsync(
                ms,
                new TabularReadOptions { Limits = strictLimits },
                AbortToken
            );
        };

        var ex = await act.Should().ThrowAsync<TabularException>();
        // Either the forged header triggers .NET ZipArchive's corrupt-entry check (g:tabular_invalid_archive) or our
        // inflated-byte budget cap fires first (g:tabular_zip_uncompressed_limit_exceeded); either way it is refused
        // before Sylvan opens the archive.
        ex.Which.Code.Should()
            .BeOneOf(
                TabularErrors.Codes.TabularZipUncompressedLimitExceeded,
                TabularErrors.Codes.TabularInvalidArchive
            );

        // Also prove InflatedBudgetReadStream enforces the exact byte cap directly on a raw deflate stream.
        await using var compressed = new MemoryStream();
        await using (var deflate = new DeflateStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            await deflate.WriteAsync(payloadBytes, AbortToken);
        }

        compressed.Position = 0;
        var budget = new InflatedByteBudget(100_000);
        await using var inflateStream = new DeflateStream(compressed, CompressionMode.Decompress, leaveOpen: true);
        await using var budgeted = new InflatedBudgetReadStream(inflateStream, budget);
        var buf = new byte[16_384];
        var actBudget = async () =>
        {
            while (await budgeted.ReadAsync(buf, AbortToken) > 0) { }
        };

        var budgetEx = await actBudget.Should().ThrowAsync<TabularException>();
        budgetEx.Which.Code.Should().Be(TabularErrors.Codes.TabularZipUncompressedLimitExceeded);
    }

    [Fact]
    public async Task should_export_stream_and_validate_format_options_and_localized_errors_without_db()
    {
        await using var sp = _BuildServices();
        var exporter = sp.GetRequiredService<ITabularExportService>();
        var reader = sp.GetRequiredService<ITabularReader>();

        static async IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows()
        {
            yield return ["SKU-1", 42.5m];
            await Task.CompletedTask;
        }

        await using var stream = new MemoryStream();
        await exporter.ExportToStreamAsync(
            stream,
            TabularFormat.Csv,
            [new TabularColumn { Key = "sku", Header = "SKU" }, new TabularColumn { Key = "price", Header = "Price" }],
            rows(),
            cancellationToken: AbortToken
        );

        stream.Position = 0;
        await using var rr = await reader.OpenAsync(stream, TabularFormat.Csv, cancellationToken: AbortToken);
        rr.Headers.Should().Equal("SKU", "Price");

        var original = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
            var en = TabularErrors.TabularInvalidEncoding();
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar");
            var ar = TabularErrors.TabularInvalidEncoding();
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ar-EG");
            var arEg = TabularErrors.TabularInvalidEncoding();

            en.Code.Should().Be(TabularErrors.Codes.TabularInvalidEncoding);
            ar.Description.Should().NotBe(en.Description);
            arEg.Description.Should().NotBe(ar.Description);
        }
        finally
        {
            CultureInfo.CurrentUICulture = original;
        }

        var invalid = new ServiceCollection();
        invalid.AddHeadlessTabular(o => o.Limits.MaxRows = 0);
        await using var invalidSp = invalid.BuildServiceProvider();
        var act = () => invalidSp.GetRequiredService<IOptions<TabularOptions>>().Value;
        act.Should().Throw<OptionsValidationException>();
    }
}
