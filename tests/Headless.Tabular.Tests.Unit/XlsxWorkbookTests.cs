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

    [Fact]
    public async Task should_write_workbook_to_async_only_non_seekable_stream_without_synchronous_io()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        var doc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    Rows = [XlsxRowDefinition.FromValues(["Col1"]), XlsxRowDefinition.FromValues(["Val1"])],
                },
            ],
        };

        await using (var raw = new MemoryStream())
        await using (var asyncOnly = new AsyncOnlyNonSeekableStream(raw))
        {
            await workbookWriter.WriteAsync(asyncOnly, doc, AbortToken);
            raw.Position = 0;
            using var spreadsheet = SpreadsheetDocument.Open(raw, isEditable: false);
            new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();
        }

        // Mid-stream AsyncRows failure must propagate the original exception without a secondary sync-IO dispose error.
        static async IAsyncEnumerable<XlsxRowDefinition> failingRows()
        {
            yield return XlsxRowDefinition.FromValues(["Col1"]);
            await Task.Yield();
            throw new InvalidTimeZoneException("async rows failed");
        }

        var failingDoc = new XlsxWorkbookDocument
        {
            Worksheets = [new XlsxWorksheetDefinition { Name = "Data", AsyncRows = failingRows() }],
        };

        await using (var raw = new MemoryStream())
        await using (var asyncOnly = new AsyncOnlyNonSeekableStream(raw))
        {
            var act = () => workbookWriter.WriteAsync(asyncOnly, failingDoc, AbortToken).AsTask();
            var ex = await act.Should().ThrowAsync<InvalidTimeZoneException>();
            ex.Which.Message.Should().Be("async rows failed");

            // A cut-off file must not look like a complete one that holds fewer rows.
            raw.Position = 0;
            var open = () => new ZipArchive(raw, ZipArchiveMode.Read, leaveOpen: true);
            open.Should().Throw<InvalidDataException>();
        }
    }

    [Fact]
    public async Task should_sanitize_style_strings_and_round_trip_xstring_worksheet_name_in_workbook_writer()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        var workbookReader = sp.GetRequiredService<ITabularWorkbookReader>();
        var reader = sp.GetRequiredService<ITabularReader>();

        const string sheetName = "Q1_x0041_";
        var style = new XlsxCellStyle
        {
            FontName = "Arial\0_x0041_\u000B\uD800",
            NumberFormat = "0.00\0_x0041_\u000B\uD800",
        };

        var doc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = sheetName,
                    Rows =
                    [
                        XlsxRowDefinition.FromValues(["Amount"]),
                        new XlsxRowDefinition { Cells = [new XlsxCellDefinition { Value = 12.34m, Style = style }] },
                    ],
                },
            ],
        };

        await using var ms = new MemoryStream();
        await workbookWriter.WriteAsync(ms, doc, AbortToken);

        // 1. All parts must be strictly valid XML 1.0 (XmlReader with CheckCharacters=true) and pass OpenXmlValidator.
        ms.Position = 0;
        using (var spreadsheet = SpreadsheetDocument.Open(ms, isEditable: false))
        {
            new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();
        }

        ms.Position = 0;
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: true))
        {
            foreach (var entry in zip.Entries)
            {
                await using var entryStream = await entry.OpenAsync(AbortToken);
                using var xmlReader = System.Xml.XmlReader.Create(
                    entryStream,
                    new System.Xml.XmlReaderSettings { CheckCharacters = true }
                );
                while (xmlReader.Read()) { }
            }

            await using var wbStream = await zip.GetEntry("xl/workbook.xml")!.OpenAsync(AbortToken);
            using var wbSr = new StreamReader(wbStream, Encoding.UTF8);
            var wbXml = await wbSr.ReadToEndAsync(AbortToken);
            wbXml.Should().Contain("name=\"Q1_x005F_x0041_\"");

            await using var stylesStream = await zip.GetEntry("xl/styles.xml")!.OpenAsync(AbortToken);
            using var stylesSr = new StreamReader(stylesStream, Encoding.UTF8);
            var stylesXml = await stylesSr.ReadToEndAsync(AbortToken);
            stylesXml.Should().Contain("formatCode=\"0.00_x005F_x0041_\"");
            stylesXml.Should().Contain("val=\"Arial_x005F_x0041_\"");
        }

        // 2. Round-trip through ITabularWorkbookReader and ITabularReader by decoded sheet name.
        ms.Position = 0;
        await using (var session = await workbookReader.OpenAsync(ms, cancellationToken: AbortToken))
        {
            session.WorksheetNames.Should().Equal(sheetName);
            session.TryGetWorksheetIndex(sheetName, out var idx).Should().BeTrue();
            idx.Should().Be(0);

            await using var sheetReader = await session.OpenWorksheetAsync(sheetName, cancellationToken: AbortToken);
            var rows = new List<TabularRow>();
            await foreach (var row in sheetReader.ReadRowsAsync(AbortToken))
            {
                rows.Add(row);
            }

            rows.Should().ContainSingle();
            rows[0].GetString("Amount").Should().Be("12.34");
        }

        ms.Position = 0;
        await using var directReader = await reader.OpenAsync(
            ms,
            TabularFormat.Xlsx,
            new TabularReadOptions { SheetName = sheetName },
            AbortToken
        );
        directReader.Headers.Should().Equal("Amount");
    }

    [Theory]
    [InlineData("A2:A10\0")]
    [InlineData("A2:A10\u000B")]
    public async Task should_reject_data_validation_sqref_with_illegal_xml_characters(string badSqref)
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        var doc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    DataValidations = [new XlsxDataValidation { Sqref = badSqref, Formula1 = "\"A,B\"" }],
                },
            ],
        };

        await using var ms = new MemoryStream();
        var act = () => workbookWriter.WriteAsync(ms, doc, AbortToken).AsTask();
        await act.Should().ThrowAsync<ArgumentException>();
        ms.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_unpaired_surrogate_in_sqref_and_sheet_name_and_allow_interior_apostrophe()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        var badSqrefDoc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    DataValidations = [new XlsxDataValidation { Sqref = "A2:A10" + '\uD800', Formula1 = "\"A,B\"" }],
                },
            ],
        };

        await using (var ms = new MemoryStream())
        {
            var act = () => workbookWriter.WriteAsync(ms, badSqrefDoc, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentException>();
            ms.Length.Should().Be(0);
        }

        var badNameDoc = new XlsxWorkbookDocument
        {
            Worksheets = [new XlsxWorksheetDefinition { Name = "Sales" + '\uD800' }],
        };

        await using (var ms = new MemoryStream())
        {
            var act = () => workbookWriter.WriteAsync(ms, badNameDoc, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentException>();
            ms.Length.Should().Be(0);
        }

        var okDoc = new XlsxWorkbookDocument { Worksheets = [new XlsxWorksheetDefinition { Name = "Q1'26" }] };

        await using var ok = new MemoryStream();
        await workbookWriter.WriteAsync(ok, okDoc, AbortToken);
        ok.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(ok, isEditable: false);
        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();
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
    public async Task should_reject_invalid_sheet_names_in_workbook_writer(string invalidSheetName)
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        var doc = new XlsxWorkbookDocument { Worksheets = [new XlsxWorksheetDefinition { Name = invalidSheetName }] };

        await using var ms = new MemoryStream();
        var act = () => workbookWriter.WriteAsync(ms, doc, AbortToken).AsTask();
        await act.Should().ThrowAsync<ArgumentException>();
        ms.Length.Should().Be(0);
    }

    [Fact]
    public async Task should_write_pre_1900_dates_as_iso8601_text_and_keep_1900_boundary_serials_in_workbook_writer()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        var doc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Dates",
                    Rows =
                    [
                        XlsxRowDefinition.FromValues(["DateOnly", "DateTime", "DateTimeOffset"]),
                        XlsxRowDefinition.FromValues([
                            new DateOnly(50, 1, 1),
                            DateTime.MinValue,
                            new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.FromHours(2)),
                        ]),
                        XlsxRowDefinition.FromValues([
                            new DateOnly(1899, 12, 31),
                            new DateTime(1900, 1, 1, 0, 0, 0),
                            new DateTimeOffset(1900, 3, 1, 0, 0, 0, TimeSpan.Zero),
                        ]),
                    ],
                },
            ],
        };

        await using var ms = new MemoryStream();
        await workbookWriter.WriteAsync(ms, doc, AbortToken);

        ms.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(ms, isEditable: false);
        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();

        var worksheet = spreadsheet.WorkbookPart!.WorksheetParts.Single().Worksheet!;
        var cells = worksheet.Descendants<Cell>().ToDictionary(c => c.CellReference!.Value!, StringComparer.Ordinal);

        cells["A2"].DataType!.Value.Should().Be(CellValues.InlineString);
        cells["A2"].InlineString!.Text!.Text.Should().Be("0050-01-01");
        cells["B2"].DataType!.Value.Should().Be(CellValues.InlineString);
        cells["B2"].InlineString!.Text!.Text.Should().Be(DateTime.MinValue.ToString("O", CultureInfo.InvariantCulture));
        cells["C2"].DataType!.Value.Should().Be(CellValues.InlineString);
        cells["C2"].InlineString!.Text!.Text.Should().Be("1900-01-01T00:00:00.0000000+02:00");

        cells["A3"].DataType!.Value.Should().Be(CellValues.InlineString);
        cells["A3"].InlineString!.Text!.Text.Should().Be("1899-12-31");
        cells["B3"].DataType.Should().BeNull();
        double.Parse(cells["B3"].CellValue!.Text, CultureInfo.InvariantCulture).Should().Be(1.0);
        cells["C3"].DataType.Should().BeNull();
        double.Parse(cells["C3"].CellValue!.Text, CultureInfo.InvariantCulture).Should().Be(61.0);
    }

    [Fact]
    public async Task should_reject_all_hidden_workbook_and_set_active_tab_when_leading_sheets_are_hidden()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        // 1. All-hidden workbook is refused before writing any bytes.
        var allHidden = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition { Name = "_meta", Visibility = XlsxWorksheetVisibility.VeryHidden },
                new XlsxWorksheetDefinition { Name = "_lists", Visibility = XlsxWorksheetVisibility.Hidden },
            ],
        };

        await using (var ms = new MemoryStream())
        {
            var act = () => workbookWriter.WriteAsync(ms, allHidden, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentException>();
            ms.Length.Should().Be(0);
        }

        // 2. Leading hidden sheets emit bookViews/workbookView activeTab pointing to first visible sheet.
        var leadingHidden = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "_meta",
                    Visibility = XlsxWorksheetVisibility.VeryHidden,
                    Rows = [XlsxRowDefinition.FromValues(["k", "v"])],
                },
                new XlsxWorksheetDefinition
                {
                    Name = "_lists",
                    Visibility = XlsxWorksheetVisibility.Hidden,
                    Rows = [XlsxRowDefinition.FromValues(["item"])],
                },
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    Visibility = XlsxWorksheetVisibility.Visible,
                    Rows = [XlsxRowDefinition.FromValues(["Col"])],
                },
            ],
        };

        await using var output = new MemoryStream();
        await workbookWriter.WriteAsync(output, leadingHidden, AbortToken);

        output.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(output, isEditable: false);
        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();

        var workbookView = spreadsheet.WorkbookPart!.Workbook!.BookViews!.Elements<WorkbookView>().Single();
        workbookView.ActiveTab!.Value.Should().Be(2u);

        var sheets = spreadsheet.WorkbookPart.Workbook.Sheets!.Elements<Sheet>().ToList();
        for (var i = 0; i < sheets.Count; i++)
        {
            var part = (WorksheetPart)spreadsheet.WorkbookPart.GetPartById(sheets[i].Id!.Value!);
            var view = part.Worksheet!.GetFirstChild<SheetViews>()!.GetFirstChild<SheetView>()!;
            if (i == 2)
            {
                view.TabSelected!.Value.Should().BeTrue();
            }
            else
            {
                view.TabSelected.Should().BeNull();
            }
        }
    }

    [Fact]
    public async Task should_reject_out_of_bounds_excel_coordinates_and_counts_up_front_in_workbook_writer()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        XlsxWorkbookDocument[] invalidDocs =
        [
            new() { Worksheets = [new XlsxWorksheetDefinition { Name = "Data", FreezeRows = 1_048_576 }] },
            new() { Worksheets = [new XlsxWorksheetDefinition { Name = "Data", FreezeRows = int.MaxValue }] },
            new() { Worksheets = [new XlsxWorksheetDefinition { Name = "Data", FreezeColumns = 16_384 }] },
            new() { Worksheets = [new XlsxWorksheetDefinition { Name = "Data", FreezeColumns = 475_254 }] },
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        MergedCells = [new XlsxMergedRange(1, 1, 1_048_577, 1)],
                    },
                ],
            },
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition { Name = "Data", MergedCells = [new XlsxMergedRange(1, 1, 1, 16_385)] },
                ],
            },
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        MergedCells = [new XlsxMergedRange(1, 1, 1, 475_255)],
                    },
                ],
            },
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        Columns = Enumerable.Range(0, 16_385).Select(_ => new XlsxColumnDefinition()).ToArray(),
                    },
                ],
            },
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        Rows = Enumerable.Repeat(XlsxRowDefinition.FromValues(["x"]), 1_048_577).ToArray(),
                    },
                ],
            },
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        Rows =
                        [
                            new XlsxRowDefinition
                            {
                                Cells = Enumerable.Range(0, 16_385).Select(_ => new XlsxCellDefinition()).ToArray(),
                            },
                        ],
                    },
                ],
            },
        ];

        foreach (var doc in invalidDocs)
        {
            await using var ms = new MemoryStream();
            var act = () => workbookWriter.WriteAsync(ms, doc, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
            ms.Length.Should().Be(0);
        }
    }

    [Fact]
    public async Task should_reject_overlapping_or_invalid_merged_cells_up_front_and_autofit_large_merge_in_bounded_memory()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        // 1. Overlapping merged ranges rejected before writing any bytes.
        var overlapping = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    MergedCells = [new XlsxMergedRange(1, 1, 1, 5), new XlsxMergedRange(1, 3, 1, 6)],
                    Rows = [XlsxRowDefinition.FromValues(["Banner"])],
                },
            ],
        };

        await using (var ms = new MemoryStream())
        {
            var act = () => workbookWriter.WriteAsync(ms, overlapping, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentException>();
            ms.Length.Should().Be(0);
        }

        // 2. Duplicate merged ranges rejected before writing any bytes.
        var duplicate = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    MergedCells = [new XlsxMergedRange(1, 1, 2, 2), new XlsxMergedRange(1, 1, 2, 2)],
                },
            ],
        };

        await using (var ms = new MemoryStream())
        {
            var act = () => workbookWriter.WriteAsync(ms, duplicate, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentException>();
            ms.Length.Should().Be(0);
        }

        // 3. Inverted merged range rejected up front before writing any bytes.
        var inverted = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    MergedCells = [new XlsxMergedRange(5, 1, 2, 1)],
                    Rows = [XlsxRowDefinition.FromValues(["Row1"])],
                },
            ],
        };

        await using (var ms = new MemoryStream())
        {
            var act = () => workbookWriter.WriteAsync(ms, inverted, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
            ms.Length.Should().Be(0);
        }

        // 4. Valid large merged range with AutoFitColumns = true does not expand per-cell HashSet / OOM.
        var largeMerge = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    AutoFitColumns = true,
                    MergedCells = [new XlsxMergedRange(1, 1, 1_000_000, 100)],
                    Rows =
                    [
                        XlsxRowDefinition.FromValues(["Wide banner spanning merged columns"]),
                        XlsxRowDefinition.FromValues(["Short"]),
                    ],
                },
            ],
        };

        await using var output = new MemoryStream();
        await workbookWriter.WriteAsync(output, largeMerge, AbortToken);
        output.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(output, isEditable: false);
        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_invalid_or_duplicate_defined_names_and_empty_formulas_up_front()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        XlsxWorkbookDocument[] invalidDocs =
        [
            // Empty post-'=' formulas in DefinedName
            new()
            {
                DefinedNames = [new XlsxDefinedName { Name = "Categories", Formula = "=" }],
                Worksheets = [new XlsxWorksheetDefinition { Name = "Data" }],
            },
            new()
            {
                DefinedNames = [new XlsxDefinedName { Name = "Categories", Formula = "=   " }],
                Worksheets = [new XlsxWorksheetDefinition { Name = "Data" }],
            },
            new()
            {
                DefinedNames = [new XlsxDefinedName { Name = "Categories", Formula = "=\0" }],
                Worksheets = [new XlsxWorksheetDefinition { Name = "Data" }],
            },
            // Duplicate workbook-scoped DefinedNames (case-insensitive)
            new()
            {
                DefinedNames =
                [
                    new XlsxDefinedName { Name = "Categories", Formula = "'Data'!$A$1" },
                    new XlsxDefinedName { Name = "categories", Formula = "'Data'!$A$2" },
                ],
                Worksheets = [new XlsxWorksheetDefinition { Name = "Data" }],
            },
            // Duplicate sheet-scoped DefinedNames
            new()
            {
                DefinedNames =
                [
                    new XlsxDefinedName
                    {
                        Name = "LocalList",
                        Formula = "'Data'!$A$1",
                        LocalSheetId = 0,
                    },
                    new XlsxDefinedName
                    {
                        Name = "locallist",
                        Formula = "'Data'!$A$2",
                        LocalSheetId = 0,
                    },
                ],
                Worksheets = [new XlsxWorksheetDefinition { Name = "Data" }],
            },
            // Out-of-range LocalSheetId (must fail up front before writing bytes)
            new()
            {
                DefinedNames =
                [
                    new XlsxDefinedName
                    {
                        Name = "OutOfRange",
                        Formula = "'Data'!$A$1",
                        LocalSheetId = 5,
                    },
                ],
                Worksheets = [new XlsxWorksheetDefinition { Name = "Data" }],
            },
            // Empty post-'=' formulas in DataValidation
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        DataValidations = [new XlsxDataValidation { Sqref = "A2:A10", Formula1 = "=" }],
                    },
                ],
            },
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        DataValidations = [new XlsxDataValidation { Sqref = "A2:A10", Formula1 = "=   " }],
                    },
                ],
            },
            new()
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        DataValidations = [new XlsxDataValidation { Sqref = "A2:A10", Formula1 = "=\0" }],
                    },
                ],
            },
        ];

        foreach (var doc in invalidDocs)
        {
            await using var ms = new MemoryStream();
            var act = () => workbookWriter.WriteAsync(ms, doc, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentException>();
            ms.Length.Should().Be(0);
        }

        // Valid: same DefinedName in workbook scope and local sheet scope + multi-range Sqref succeeds.
        var validDoc = new XlsxWorkbookDocument
        {
            DefinedNames =
            [
                new XlsxDefinedName { Name = "Categories", Formula = "'Data'!$A$1:$A$2" },
                new XlsxDefinedName
                {
                    Name = "Categories",
                    Formula = "'Data'!$B$1:$B$2",
                    LocalSheetId = 0,
                },
                new XlsxDefinedName
                {
                    Name = "_xlnm.Print_Area",
                    Formula = "'Data'!$A$1:$B$2",
                    LocalSheetId = 0,
                },
            ],
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    DataValidations = [new XlsxDataValidation { Sqref = "A2:A10 B2:B10", Formula1 = "=Categories" }],
                },
            ],
        };

        await using var validOutput = new MemoryStream();
        await workbookWriter.WriteAsync(validOutput, validDoc, AbortToken);
        validOutput.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(validOutput, isEditable: false);
        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();
    }

    [Theory]
    [InlineData("My List")]
    [InlineData("1List")]
    [InlineData(".List")]
    [InlineData("List-1")]
    [InlineData("A1")]
    [InlineData("xfd1048576")]
    [InlineData("R")]
    [InlineData("c")]
    [InlineData("RC")]
    [InlineData("R1C1")]
    [InlineData("r2c")]
    public async Task should_refuse_a_defined_name_excel_does_not_accept(string name)
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        await using var output = new MemoryStream();

        var act = () => workbookWriter.WriteAsync(output, _WorkbookWithDefinedName(name), AbortToken).AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
        output.Length.Should().Be(0);
    }

    [Theory]
    [InlineData("_lists.Categories")]
    [InlineData("\\List?")]
    [InlineData("\u0642\u0627\u0626\u0645\u0629_1")] // Arabic letters
    [InlineData("\u0938\u0942\u091A\u0940")] // Hindi letters with combining vowel signs
    [InlineData("\uD840\uDC0B\u540D")] // a Chinese letter outside the basic plane
    [InlineData("Rate")]
    [InlineData("R2D2")]
    [InlineData("R20240101")]
    [InlineData("XFE1")]
    public async Task should_write_a_defined_name_excel_accepts(string name)
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        await using var output = new MemoryStream();

        await workbookWriter.WriteAsync(output, _WorkbookWithDefinedName(name), AbortToken);

        output.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(output, isEditable: false);
        var definedName = spreadsheet.WorkbookPart!.Workbook!.DefinedNames!.Elements<DefinedName>().Single();
        definedName.Name!.Value.Should().Be(name);
    }

    [Theory]
    [InlineData("not-a-range")]
    [InlineData("XFE1:XFE10")]
    [InlineData("A1048577")]
    [InlineData("A10:A2")]
    [InlineData("A:3")]
    [InlineData("A1:B2:C3")]
    [InlineData(":")]
    [InlineData("$")]
    [InlineData("A1$")]
    [InlineData("A$1$2")]
    [InlineData("$A$B1")]
    [InlineData("$$A$$1")]
    [InlineData("$1$2:$3$4")]
    [InlineData("$$1:$$3")]
    [InlineData("A$:C$")]
    public async Task should_refuse_a_data_validation_range_outside_the_grid(string sqref)
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        await using var output = new MemoryStream();

        var act = () => workbookWriter.WriteAsync(output, _WorkbookWithDataValidation(sqref), AbortToken).AsTask();

        await act.Should().ThrowAsync<ArgumentException>();
        output.Length.Should().Be(0);
    }

    [Theory]
    [InlineData("B3", "B3")]
    [InlineData("$A$2:$A$10", "A2:A10")]
    [InlineData(" a2:b10  $D$4 ", "A2:B10 D4")]
    [InlineData("A:C", "A1:C1048576")]
    [InlineData("$2:$3", "A2:XFD3")]
    [InlineData("A$2:$B10", "A2:B10")]
    [InlineData("$A:C", "A1:C1048576")]
    public async Task should_write_a_data_validation_range_as_plain_cells(string sqref, string expected)
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        await using var output = new MemoryStream();

        await workbookWriter.WriteAsync(output, _WorkbookWithDataValidation(sqref), AbortToken);

        output.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(output, isEditable: false);
        var worksheet = spreadsheet.WorkbookPart!.WorksheetParts.Single().Worksheet!;
        var validation = worksheet.Descendants<DataValidation>().Single();
        validation.SequenceOfReferences!.InnerText.Should().Be(expected);
    }

    [Fact]
    public async Task should_refuse_an_invalid_row_that_arrives_while_streaming()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        XlsxRowDefinition[] invalidRows =
        [
            new() { Cells = [], Height = 0 },
            XlsxRowDefinition.FromValues(["x"], rowStyle: new XlsxCellStyle { FontSize = double.NaN }),
            new()
            {
                Cells =
                [
                    new XlsxCellDefinition
                    {
                        Value = "x",
                        Style = new XlsxCellStyle { FontSize = -1 },
                    },
                ],
            },
            new() { Cells = Enumerable.Repeat(new XlsxCellDefinition(), 16_385).ToArray() },
        ];

        foreach (var invalidRow in invalidRows)
        {
            var workbook = new XlsxWorkbookDocument
            {
                Worksheets =
                [
                    new XlsxWorksheetDefinition
                    {
                        Name = "Data",
                        AsyncRows = new[] { XlsxRowDefinition.FromValues(["valid"]), invalidRow }.ToAsyncEnumerable(),
                    },
                ],
            };
            await using var output = new MemoryStream();
            var act = () => workbookWriter.WriteAsync(output, workbook, AbortToken).AsTask();

            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }
    }

    private static XlsxWorkbookDocument _WorkbookWithDefinedName(string name) =>
        new()
        {
            DefinedNames = [new XlsxDefinedName { Name = name, Formula = "'Data'!$A$1" }],
            Worksheets = [new XlsxWorksheetDefinition { Name = "Data" }],
        };

    private static XlsxWorkbookDocument _WorkbookWithDataValidation(string sqref) =>
        new()
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    DataValidations = [new XlsxDataValidation { Sqref = sqref, Formula1 = "\"A,B\"" }],
                },
            ],
        };

    [Fact]
    public async Task should_treat_empty_or_whitespace_number_format_as_unset_and_fall_back_to_style_column_and_type_defaults()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        var doc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    Columns =
                    [
                        new XlsxColumnDefinition { NumberFormat = "   " },
                        new XlsxColumnDefinition { NumberFormat = "#,##0.00" },
                        new XlsxColumnDefinition { NumberFormat = "" },
                        new XlsxColumnDefinition { NumberFormat = "   " },
                    ],
                    Rows =
                    [
                        new XlsxRowDefinition
                        {
                            Cells =
                            [
                                // Empty cell NumberFormat + whitespace style/column NumberFormat -> falls back to DateOnly default "yyyy-mm-dd"
                                new XlsxCellDefinition
                                {
                                    Value = new DateOnly(2026, 5, 1),
                                    NumberFormat = "",
                                    Style = new XlsxCellStyle { NumberFormat = "   " },
                                },
                                // Whitespace cell NumberFormat -> falls back to column NumberFormat "#,##0.00"
                                new XlsxCellDefinition { Value = 1234.50m, NumberFormat = "  " },
                                // Empty cell/column NumberFormat -> falls back to Decimal default "0.00"
                                new XlsxCellDefinition { Value = 99.95m, NumberFormat = "" },
                                // Empty cell NumberFormat -> falls back to style NumberFormat "dd/mm/yyyy"
                                new XlsxCellDefinition
                                {
                                    Value = new DateOnly(2026, 5, 2),
                                    NumberFormat = "",
                                    Style = new XlsxCellStyle { NumberFormat = "dd/mm/yyyy" },
                                },
                            ],
                        },
                    ],
                },
            ],
        };

        await using var ms = new MemoryStream();
        await workbookWriter.WriteAsync(ms, doc, AbortToken);

        ms.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(ms, isEditable: false);
        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();

        var numFmts = spreadsheet
            .WorkbookPart!.WorkbookStylesPart!.Stylesheet!.NumberingFormats!.Elements<NumberingFormat>()
            .Select(f => f.FormatCode!.Value!)
            .ToList();

        numFmts.Should().NotContain(string.Empty);
        numFmts.Should().NotContain(f => string.IsNullOrWhiteSpace(f));
        numFmts.Should().Contain(["yyyy-mm-dd", "#,##0.00", "0.00", "dd/mm/yyyy"]);
    }

    [Fact]
    public async Task should_reject_invalid_widths_heights_font_sizes_and_min_max_widths_up_front_in_workbook_writer()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();

        // 0.004 is written as 0, and 410 is above every limit Excel has for a width, a height, or a font size.
        double[] badSizes = [0, -5, 0.004, 410, double.NaN, double.PositiveInfinity, double.NegativeInfinity];

        foreach (var bad in badSizes)
        {
            XlsxWorkbookDocument[] invalidDocs =
            [
                new()
                {
                    Worksheets =
                    [
                        new XlsxWorksheetDefinition
                        {
                            Name = "Data",
                            Columns = [new XlsxColumnDefinition { Width = bad }],
                        },
                    ],
                },
                new()
                {
                    Worksheets =
                    [
                        new XlsxWorksheetDefinition
                        {
                            Name = "Data",
                            Columns = [new XlsxColumnDefinition { MinWidth = bad }],
                        },
                    ],
                },
                new()
                {
                    Worksheets =
                    [
                        new XlsxWorksheetDefinition
                        {
                            Name = "Data",
                            Columns = [new XlsxColumnDefinition { MaxWidth = bad }],
                        },
                    ],
                },
                new()
                {
                    Worksheets =
                    [
                        new XlsxWorksheetDefinition
                        {
                            Name = "Data",
                            Rows = [new XlsxRowDefinition { Height = bad, Cells = [] }],
                        },
                    ],
                },
                new()
                {
                    Worksheets =
                    [
                        new XlsxWorksheetDefinition
                        {
                            Name = "Data",
                            Rows =
                            [
                                XlsxRowDefinition.FromValues(["x"], rowStyle: new XlsxCellStyle { FontSize = bad }),
                            ],
                        },
                    ],
                },
                new()
                {
                    Worksheets =
                    [
                        new XlsxWorksheetDefinition
                        {
                            Name = "Data",
                            Rows =
                            [
                                new XlsxRowDefinition
                                {
                                    Cells =
                                    [
                                        new XlsxCellDefinition
                                        {
                                            Value = "x",
                                            Style = new XlsxCellStyle { FontSize = bad },
                                        },
                                    ],
                                },
                            ],
                        },
                    ],
                },
            ];

            foreach (var doc in invalidDocs)
            {
                await using var ms = new MemoryStream();
                var act = () => workbookWriter.WriteAsync(ms, doc, AbortToken).AsTask();
                await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
                ms.Length.Should().Be(0);
            }
        }

        // MinWidth > MaxWidth (default MaxWidth = 60) rejected up front before writing any bytes.
        var invertedMinMax = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    AutoFitColumns = true,
                    Columns = [new XlsxColumnDefinition { MinWidth = 80 }],
                    Rows = [XlsxRowDefinition.FromValues(["x"])],
                },
            ],
        };

        await using (var ms = new MemoryStream())
        {
            var act = () => workbookWriter.WriteAsync(ms, invertedMinMax, AbortToken).AsTask();
            await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
            ms.Length.Should().Be(0);
        }
    }

    [Theory]
    [InlineData(0.01, 0.01, 1, "0.01", "0.01", "1")]
    [InlineData(255, 409, 409, "255", "409", "409")]
    public async Task should_write_the_smallest_and_the_largest_sizes_excel_accepts(
        double width,
        double height,
        double fontSize,
        string expectedWidth,
        string expectedHeight,
        string expectedFontSize
    )
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        var style = new XlsxCellStyle { FontSize = fontSize };
        var workbook = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    Columns =
                    [
                        new XlsxColumnDefinition
                        {
                            Width = width,
                            MinWidth = width,
                            MaxWidth = width,
                        },
                    ],
                    Rows = [XlsxRowDefinition.FromValues(["x"], rowStyle: style, height: height)],
                },
            ],
        };

        await using var output = new MemoryStream();
        await workbookWriter.WriteAsync(output, workbook, AbortToken);

        output.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(output, isEditable: false);
        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();
        var worksheet = spreadsheet.WorkbookPart!.WorksheetParts.Single().Worksheet!;
        worksheet.Descendants<Column>().Single().Width!.InnerText.Should().Be(expectedWidth);
        worksheet.Descendants<Row>().Single().Height!.InnerText.Should().Be(expectedHeight);
        spreadsheet
            .WorkbookPart!.WorkbookStylesPart!.Stylesheet!.Fonts!.Descendants<FontSize>()
            .Select(static size => size.Val!.InnerText)
            .Should()
            .Contain(expectedFontSize);
    }

    [Fact]
    public async Task should_leave_out_a_merged_range_of_one_cell()
    {
        var oneCell = new XlsxMergedRange(1, 1, 1, 1);

        (await _WriteMergedCellsAsync(oneCell)).Should().BeNull();

        var merged = await _WriteMergedCellsAsync(oneCell, new XlsxMergedRange(2, 1, 2, 3));
        merged!.Count!.Value.Should().Be(1);
        merged.Elements<MergeCell>().Select(static cell => cell.Reference!.Value).Should().Equal("A2:C2");
    }

    private async Task<MergeCells?> _WriteMergedCellsAsync(params XlsxMergedRange[] ranges)
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        var workbook = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    MergedCells = ranges,
                    Rows = [XlsxRowDefinition.FromValues(["title"])],
                },
            ],
        };

        await using var output = new MemoryStream();
        await workbookWriter.WriteAsync(output, workbook, AbortToken);

        output.Position = 0;
        using var spreadsheet = SpreadsheetDocument.Open(output, isEditable: false);
        new OpenXmlValidator(FileFormatVersions.Office2019).Validate(spreadsheet, AbortToken).Should().BeEmpty();

        return spreadsheet.WorkbookPart!.WorksheetParts.Single().Worksheet!.Elements<MergeCells>().SingleOrDefault();
    }

    [Fact]
    public async Task should_read_xlsx_and_classify_ole2_xls_on_seekable_stream_with_one_byte_reads()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        var workbookReader = sp.GetRequiredService<ITabularWorkbookReader>();

        var doc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    Rows = [XlsxRowDefinition.FromValues(["Code"]), XlsxRowDefinition.FromValues(["A-1"])],
                },
            ],
        };

        await using var xlsx = new MemoryStream();
        await workbookWriter.WriteAsync(xlsx, doc, AbortToken);
        xlsx.Position = 0;

        await using (var slowXlsx = new OneBytePerReadSeekableStream(xlsx))
        await using (var session = await workbookReader.OpenAsync(slowXlsx, cancellationToken: AbortToken))
        {
            session.WorksheetNames.Should().Equal("Data");
            await using var reader = await session.OpenWorksheetAsync("Data", cancellationToken: AbortToken);
            reader.Headers.Should().Equal("Code");
        }

        byte[] ole2Bytes = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x00, 0x00];
        await using var ole2 = new MemoryStream(ole2Bytes);
        await using var slowOle2 = new OneBytePerReadSeekableStream(ole2);

        var act = async () =>
        {
            await using var _ = await workbookReader.OpenAsync(slowOle2, cancellationToken: AbortToken);
        };

        var ex = await act.Should().ThrowAsync<TabularException>();
        ex.Which.Code.Should().Be(TabularErrors.Codes.TabularUnsupportedFormat);
    }

    [Fact]
    public async Task should_reject_xlsx_when_central_directory_claims_more_compressed_bytes_than_archive_length()
    {
        await using var sp = _BuildServices();
        var workbookWriter = sp.GetRequiredService<IXlsxWorkbookWriter>();
        var workbookReader = sp.GetRequiredService<ITabularWorkbookReader>();

        var doc = new XlsxWorkbookDocument
        {
            Worksheets =
            [
                new XlsxWorksheetDefinition
                {
                    Name = "Data",
                    Rows = [XlsxRowDefinition.FromValues(["Code"]), XlsxRowDefinition.FromValues(["A-1"])],
                },
            ],
        };

        await using var baseStream = new MemoryStream();
        await workbookWriter.WriteAsync(baseStream, doc, AbortToken);
        var originalBytes = baseStream.ToArray();
        var archiveLength = (uint)originalBytes.Length;

        // Case 1: a single entry claims CompressedLength larger than the archive itself.
        var singleEntryTooLarge = (byte[])originalBytes.Clone();
        _PatchCentralDirectoryCompressedSizes(singleEntryTooLarge, (index, current) =>
            index == 0 ? archiveLength + 1u : current
        );

        await using (var ms = new MemoryStream(singleEntryTooLarge))
        {
            var act = async () =>
            {
                await using var _ = await workbookReader.OpenAsync(ms, cancellationToken: AbortToken);
            };

            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularInvalidArchive);
        }

        // Case 2: each entry individually fits within archiveLength, but together they claim more bytes than the archive holds.
        var sumExceedsArchive = (byte[])originalBytes.Clone();
        var halfPlusOne = (archiveLength / 2u) + 1u;
        _PatchCentralDirectoryCompressedSizes(sumExceedsArchive, (index, current) => index < 2 ? halfPlusOne : current);

        await using (var ms = new MemoryStream(sumExceedsArchive))
        {
            var act = async () =>
            {
                await using var _ = await workbookReader.OpenAsync(ms, cancellationToken: AbortToken);
            };

            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularInvalidArchive);
        }
    }

    private static void _PatchCentralDirectoryCompressedSizes(byte[] zipBytes, Func<int, uint, uint> computeSize)
    {
        // Locate End of Central Directory record (PK\x05\x06) from the end of the archive.
        var eocdOffset = -1;
        for (var i = zipBytes.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(i, 4)) == 0x06054B50u)
            {
                eocdOffset = i;
                break;
            }
        }

        eocdOffset.Should().BeGreaterThanOrEqualTo(0);

        var entryCount = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(eocdOffset + 10, 2));
        var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(eocdOffset + 16, 4));
        entryCount.Should().BeGreaterThanOrEqualTo(2);

        for (var i = 0; i < entryCount; i++)
        {
            BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(offset, 4)).Should().Be(0x02014B50u);

            var currentCompressed = BinaryPrimitives.ReadUInt32LittleEndian(zipBytes.AsSpan(offset + 20, 4));
            var updatedCompressed = computeSize(i, currentCompressed);
            BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(offset + 20, 4), updatedCompressed);

            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(offset + 28, 2));
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(offset + 30, 2));
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(offset + 32, 2));
            offset += 46 + nameLen + extraLen + commentLen;
        }
    }

    [Fact]
    public void should_throw_argument_null_when_row_definition_from_values_receives_null()
    {
        var act = () => XlsxRowDefinition.FromValues(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("values");
    }

    private sealed class OneBytePerReadSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, Math.Min(1, count));

        public override int Read(Span<byte> buffer) => buffer.IsEmpty ? 0 : inner.Read(buffer[..1]);

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => inner.ReadAsync(buffer, offset, Math.Min(1, count), cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            buffer.IsEmpty ? ValueTask.FromResult(0) : inner.ReadAsync(buffer[..1], cancellationToken);

        public override void Flush() => inner.Flush();

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
