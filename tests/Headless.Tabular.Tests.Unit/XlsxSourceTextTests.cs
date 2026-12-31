// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using System.Text;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class XlsxSourceTextTests : TestBase
{
    private static readonly TabularReadOptions _SourceText = new()
    {
        HasHeaderRow = false,
        SkipEmptyRows = false,
        FormatNumbers = true,
        UppercaseBooleans = true,
        IncludeErrorText = true,
        IncludeTrailingEmptyRows = true,
    };

    // Styles of the test workbook: 1 is 00000, 2 is a date, 3 is 0.00.
    [Theory]
    [InlineData("""<c><v>0.30000000000000004</v></c>""", "0.3")]
    [InlineData("""<c><v>12345678901234567890</v></c>""", "12345678901234567890")]
    [InlineData("""<c t="b"><v>1</v></c>""", "TRUE")]
    [InlineData("""<c t="b"><v>0</v></c>""", "FALSE")]
    [InlineData("""<c t="e"><v>#N/A</v></c>""", "#N/A")]
    [InlineData("""<c t="e"><v>#SPILL!</v></c>""", "#SPILL!")]
    [InlineData("""<c s="1"><v>123</v></c>""", "00123")]
    [InlineData("""<c s="1"><v>-123</v></c>""", "-00123")]
    [InlineData("""<c s="1"><v>1234567</v></c>""", "1234567")]
    [InlineData("""<c s="1"><v>1.5</v></c>""", "1.5")]
    [InlineData("""<c s="1"><v>5.0</v></c>""", "00005")]
    [InlineData("""<c s="3"><v>7</v></c>""", "7")]
    [InlineData("""<c s="2"><v>45000</v></c>""", "2023-03-15")]
    [InlineData("""<c><v>19.999999999999996</v></c>""", "20")]
    [InlineData("""<c><v>1E+20</v></c>""", "100000000000000000000")]
    [InlineData("""<c><v>1.5E+40</v></c>""", "1.5E+40")]
    [InlineData("""<c><v>1E-5</v></c>""", "0.00001")]
    [InlineData("""<c><v>1E-40</v></c>""", "1E-40")]
    [InlineData("""<c><v>-0</v></c>""", "0")]
    [InlineData("""<c><v>007</v></c>""", "7")]
    [InlineData("""<c><v><![CDATA[7]]></v></c>""", "7")]
    public async Task should_read_the_text_a_person_sees_when_asked(string cell, string expected)
    {
        await using var reader = await _OpenAsync(_Workbook($"<row r=\"1\">{cell}</row>"), _SourceText);

        (await _ReadAllAsync(reader)).Should().ContainSingle().Which.Values.Should().Equal(expected);
    }

    [Theory]
    [InlineData("""<c><v>0.30000000000000004</v></c>""", "0.30000000000000004")]
    [InlineData("""<c><v>12345678901234567890</v></c>""", "1.2345678901234567E+19")]
    [InlineData("""<c t="b"><v>1</v></c>""", "true")]
    [InlineData("""<c t="e"><v>#N/A</v></c>""", null)]
    [InlineData("""<c s="1"><v>123</v></c>""", "123")]
    public async Task should_keep_the_default_text_when_not_asked(string cell, string? expected)
    {
        await using var reader = await _OpenAsync(
            _Workbook($"<row r=\"1\">{cell}</row>"),
            new TabularReadOptions { HasHeaderRow = false }
        );

        (await _ReadAllAsync(reader)).Should().ContainSingle().Which.Values.Should().Equal(expected);
    }

    [Fact]
    public async Task should_read_cdata_values_with_default_options()
    {
        var workbook = _Workbook(
            """<row r="1"><c><v><![CDATA[7]]></v></c><c t="s"><v>0</v></c><c t="inlineStr"><is><t>a<![CDATA[<b>]]>c</t></is></c><c t="str"><v><![CDATA[x]]></v></c></row>""",
            "<si><t><![CDATA[shared]]></t></si>"
        );

        await using var reader = await _OpenAsync(workbook, new TabularReadOptions { HasHeaderRow = false });

        (await _ReadAllAsync(reader)).Should().ContainSingle().Which.Values.Should().Equal("7", "shared", "a<b>c", "x");
    }

    [Fact]
    public async Task should_list_the_error_and_return_its_text()
    {
        await using var reader = await _OpenAsync(
            _Workbook("""<row r="1"><c t="e"><v>#N/A</v></c></row>"""),
            _SourceText
        );

        (await _ReadAllAsync(reader))[0].Values.Should().Equal("#N/A");
        reader.Errors.Should().ContainSingle().Which.Code.Should().Be(TabularErrors.Codes.TabularFormulaError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_read_a_header_error_as_an_empty_header(bool includeErrorText)
    {
        var workbook = _Workbook(
            """<row r="1"><c t="e"><v>#N/A</v></c><c t="str"><v>b</v></c></row><row r="2"><c><v>1</v></c></row>"""
        );

        await using var reader = await _OpenAsync(
            workbook,
            new TabularReadOptions { IncludeErrorText = includeErrorText }
        );

        reader.Headers.Should().Equal("", "b");
    }

    [Fact]
    public async Task should_not_take_extension_elements_for_the_elements_they_are_named_after()
    {
        // Excel writes x15:workbookPr after the real one, and its missing date1904 attribute means nothing.
        const string x15 = "http://schemas.microsoft.com/office/spreadsheetml/2010/11/main";
        var workbook = _Workbook(
            """<row r="1"><c s="2"><v>45000</v><extLst><ext><v>1</v></ext></extLst></c><extLst><ext><c><v>9</v></c></ext></extLst></row>""",
            workbookStart: """<workbookPr date1904="1"/>""",
            workbookEnd: $"""<extLst><ext xmlns:x15="{x15}"><x15:workbookPr chartTrackingRefBase="1"/><x15:sheet name="No"/></ext></extLst>"""
        );

        await using var reader = await _OpenAsync(workbook, new TabularReadOptions { HasHeaderRow = false });

        (await _ReadAllAsync(reader)).Should().ContainSingle().Which.Values.Should().Equal("2027-03-16");
    }

    [Fact]
    public async Task should_stop_between_rows_without_a_value_when_canceled()
    {
        var workbook = _Workbook(
            """<row r="1"><c><v>1</v></c></row>""" + string.Concat(Enumerable.Repeat("<row/>", 100))
        );
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await using var reader = await _OpenAsync(workbook, new TabularReadOptions { HasHeaderRow = false });

        await using var rows = reader.ReadRowsAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        (await rows.MoveNextAsync()).Should().BeTrue();
        await cancellation.CancelAsync();

        var act = async () => await rows.MoveNextAsync();
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_count_xml_names_against_the_memory_cap()
    {
        var names = string.Concat(Enumerable.Range(0, 20_000).Select(static i => $"<n{i}/>"));
        var workbook = _Workbook("<row><c><v>1</v></c></row>", afterSheetData: names);

        var act = async () =>
        {
            await using var reader = await _OpenAsync(workbook, _Capped(1024 * 1024));
            await _ReadAllAsync(reader);
        };

        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularErrors.Codes.TabularRetainedMemoryLimitExceeded);
    }

    [Fact]
    public async Task should_count_the_attributes_of_one_element_against_the_memory_cap()
    {
        var attributes = string.Concat(Enumerable.Repeat(" a=\"\"", 1_000_000));
        var workbook = _Workbook($"<row><c{attributes}/></row>");

        var before = GC.GetAllocatedBytesForCurrentThread();
        var act = async () => await _OpenAsync(workbook, _Capped(16 * 1024 * 1024));

        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularErrors.Codes.TabularRetainedMemoryLimitExceeded);
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(64 * 1024 * 1024);
    }

    [Fact]
    public async Task should_count_the_folder_of_the_workbook_for_every_sheet()
    {
        // 100 relationships of a few bytes each, in a folder with a name of 20,000 characters.
        var workbook = _Workbook("<row/>", folder: new string('f', 20_000), relationshipCount: 100);

        var act = async () => await _OpenAsync(workbook, _Capped(1024 * 1024));

        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularErrors.Codes.TabularRetainedMemoryLimitExceeded);
    }

    [Fact]
    public async Task should_find_a_date_format_that_is_wrapped_in_alternate_content()
    {
        var workbook = _Workbook("""<row r="1"><c s="4"><v>45000</v></c></row>""");

        await using var reader = await _OpenAsync(workbook, new TabularReadOptions { HasHeaderRow = false });

        (await _ReadAllAsync(reader)).Should().ContainSingle().Which.Values.Should().Equal("2023-03-15");
    }

    [Fact]
    public async Task should_refuse_xml_that_nests_too_deep()
    {
        var nested = string.Concat(Enumerable.Repeat("<n>", 100)) + string.Concat(Enumerable.Repeat("</n>", 100));
        var workbook = _Workbook("<row><c><v>1</v></c></row>", afterSheetData: nested);

        var act = async () =>
        {
            await using var reader = await _OpenAsync(workbook, new TabularReadOptions { HasHeaderRow = false });
            await _ReadAllAsync(reader);
        };

        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularErrors.Codes.TabularInvalidArchive);
    }

    [Fact]
    public async Task should_write_numbers_in_the_read_culture()
    {
        var options = new TabularReadOptions
        {
            HasHeaderRow = false,
            FormatNumbers = true,
            Culture = CultureInfo.GetCultureInfo("de-DE"),
        };

        await using var reader = await _OpenAsync(
            _Workbook("""<row r="1"><c><v>0.30000000000000004</v></c></row>"""),
            options
        );

        (await _ReadAllAsync(reader))[0].Values.Should().Equal("0,3");
    }

    [Fact]
    public async Task should_tell_absent_rows_stored_rows_and_empty_cells_apart()
    {
        var workbook = _Workbook(
            """<row r="1"><c r="A1"><v>1</v></c><c r="B1"><v>2</v></c><c r="C1"><v>3</v></c></row>"""
                + """<row r="3"/><row r="4"><c r="A4" s="1"/><c r="B4" s="1"/></row>"""
                + """<row r="5"><c r="A5"><v>5</v></c></row><row r="6"><c r="D6" s="1"/></row><row r="7"/>"""
        );

        await using var reader = await _OpenAsync(workbook, _SourceText);
        var rows = await _ReadAllAsync(reader);

        rows.Select(static row => (row.RowNumber, row.IsStored, row.FieldCount, row.Values.Count))
            .Should()
            .Equal(
                (1, true, 3, 3),
                (2, false, 0, 3),
                (3, true, 0, 3),
                (4, true, 2, 3),
                (5, true, 1, 3),
                (6, true, 4, 3),
                (7, true, 0, 3)
            );
    }

    [Fact]
    public async Task should_describe_empty_rows_and_drop_trailing_ones_by_default()
    {
        var workbook = _Workbook(
            """<row r="1"><c r="A1"><v>1</v></c></row><row r="3"/><row r="4"><c r="A4" s="1"/></row>"""
                + """<row r="6"><c r="A6"><v>6</v></c></row><row r="7"/><row r="8"><c r="A8" s="1"/></row>"""
        );

        await using var reader = await _OpenAsync(
            workbook,
            new TabularReadOptions { HasHeaderRow = false, SkipEmptyRows = false }
        );

        (await _ReadAllAsync(reader))
            .Select(static row => (row.RowNumber, row.IsStored, row.FieldCount))
            .Should()
            .Equal((1, true, 1), (2, false, 0), (3, true, 0), (4, true, 1), (5, false, 0), (6, true, 1));
    }

    [Fact]
    public async Task should_number_rows_and_cells_that_carry_no_reference()
    {
        var workbook = _Workbook("<row><c><v>1</v></c></row><row/><row><c/><c><v>3</v></c></row>");

        await using var reader = await _OpenAsync(workbook, new TabularReadOptions { HasHeaderRow = false });

        var rows = await _ReadAllAsync(reader);
        rows.Select(static row => row.RowNumber).Should().Equal(1, 3);
        rows[1].Values.Should().Equal(null, "3");
    }

    [Fact]
    public async Task should_ignore_row_elements_after_the_sheet_data()
    {
        var workbook = _Workbook(
            """<row r="1"><c><v>1</v></c></row>""",
            afterSheetData: "<controls><anchor><row>5</row></anchor></controls>"
        );

        await using var reader = await _OpenAsync(workbook, _SourceText);

        (await _ReadAllAsync(reader)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_not_merge_a_string_that_ends_with_a_phonetic_guide_into_the_next()
    {
        var workbook = _Workbook(
            """<row r="1"><c t="s"><v>0</v></c><c t="s"><v>1</v></c></row>""",
            """<si><r><t>東</t></r><r><t>京</t></r><rPh sb="0" eb="2"><t>トウキョウ</t></rPh></si><si><t>next</t></si>"""
        );

        await using var reader = await _OpenAsync(workbook, new TabularReadOptions { HasHeaderRow = false });

        (await _ReadAllAsync(reader))[0].Values.Should().Equal("東京", "next");
    }

    [Theory]
    [InlineData("""<row r="1"><c t="s"><v>9</v></c></row>""")]
    [InlineData("""<row r="1"><c t="b"><v>true</v></c></row>""")]
    [InlineData("""<row r="1"><c t="zz"><v>1</v></c></row>""")]
    [InlineData("""<row r="1"><c><v>abc</v></c></row>""")]
    [InlineData("""<row r="1"><c t="d"><v>soon</v></c></row>""")]
    [InlineData("""<row r="2147483647"/><row/>""")]
    [InlineData("""<row r="1"><c><v>1</c></row>""")]
    public async Task should_fail_with_a_code_when_a_cell_is_damaged(string rows)
    {
        var act = async () =>
        {
            await using var reader = await _OpenAsync(
                _Workbook(rows, "<si><t>a</t></si>"),
                new TabularReadOptions { HasHeaderRow = false }
            );
            await _ReadAllAsync(reader);
        };

        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularErrors.Codes.TabularInvalidArchive);
    }

    [Theory]
    [InlineData("<si><t>{0}</t></si>")]
    [InlineData("<si><t><![CDATA[{0}]]></t></si>")]
    public async Task should_stop_at_the_memory_cap_before_a_large_shared_string_is_retained(string template)
    {
        const int textLength = 64 * 1024 * 1024;
        const long cap = 2 * 1024 * 1024;
        var workbook = _Workbook(
            """<row r="1"><c t="s"><v>0</v></c></row>""",
            string.Format(CultureInfo.InvariantCulture, template, new string('x', textLength))
        );
        var options = _Capped(cap);
        // The guards before the parser read the whole archive too, so only the difference to them is measured.
        await using var stream = new MemoryStream(workbook);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var act = async () => await _CreateReader().OpenAsync(stream, TabularFormat.Xlsx, options, AbortToken);
        var exception = (await act.Should().ThrowAsync<TabularException>()).Which;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        exception.Code.Should().Be(TabularErrors.Codes.TabularRetainedMemoryLimitExceeded);
        allocated.Should().BeLessThan(textLength / 2);
    }

    [Fact]
    public async Task should_count_every_shared_string_against_the_memory_cap()
    {
        var strings = string.Concat(Enumerable.Repeat("<si><t>0123456789</t></si>", 10_000));
        var workbook = _Workbook("""<row r="1"><c t="s"><v>9999</v></c></row>""", strings);

        // 10,000 strings of 10 characters take 520,000 bytes, and the sheet name and relationship a few hundred.
        await using (var reader = await _OpenAsync(workbook, _Capped(530_000)))
        {
            (await _ReadAllAsync(reader))[0].Values.Should().Equal("0123456789");
        }

        var act = async () => await _OpenAsync(workbook, _Capped(500_000));
        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularErrors.Codes.TabularRetainedMemoryLimitExceeded);
    }

    [Fact]
    public async Task should_count_the_copy_of_a_non_seekable_input_and_the_current_row()
    {
        var workbook = _Workbook(
            $"""<row r="1"><c t="str"><v>{new string('x', 200_000)}</v></c></row>""",
            compression: CompressionLevel.NoCompression
        );
        await using var forwardOnly = new ForwardOnlyStream(workbook);

        var copy = async () =>
            await _CreateReader().OpenAsync(forwardOnly, TabularFormat.Xlsx, _Capped(100_000), AbortToken);
        var row = async () => await _OpenAsync(workbook, _Capped(300_000));

        foreach (var act in new[] { copy, row })
        {
            (await act.Should().ThrowAsync<TabularException>())
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularRetainedMemoryLimitExceeded);
        }
    }

    [Fact]
    public async Task should_read_the_right_strings_after_a_worksheet_hit_the_memory_cap()
    {
        var workbook = _Workbook(
            """<row r="1"><c t="s"><v>0</v></c><c t="s"><v>1</v></c></row>""",
            $"<si><t>first</t></si><si><t>{new string('x', 300_000)}</t></si>"
        );
        var services = new ServiceCollection().AddHeadlessTabular().BuildServiceProvider();
        await using var session = await services
            .GetRequiredService<ITabularWorkbookReader>()
            .OpenAsync(new MemoryStream(workbook), cancellationToken: AbortToken);

        var act = async () => await session.OpenWorksheetAsync(0, _Capped(100_000), AbortToken);
        await act.Should().ThrowAsync<TabularException>();

        await using var reader = await session.OpenWorksheetAsync(
            0,
            new TabularReadOptions { HasHeaderRow = false },
            AbortToken
        );
        var values = (await _ReadAllAsync(reader))[0].Values;
        values[0].Should().Be("first");
        values[1].Should().HaveLength(300_000);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task should_refuse_a_memory_cap_that_is_not_positive(long cap)
    {
        var act = async () => await _OpenAsync(_Workbook("<row/>"), _Capped(cap));

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private static TabularReadOptions _Capped(long cap) =>
        new()
        {
            HasHeaderRow = false,
            Limits = new TabularLimitsOptions
            {
                MaxRetainedBytes = cap,
                Zip = new TabularZipLimitsOptions { MaxCompressionRatio = 100_000 },
            },
        };

    private ValueTask<ITabularRowReader> _OpenAsync(byte[] workbook, TabularReadOptions options) =>
        _CreateReader().OpenAsync(new MemoryStream(workbook), TabularFormat.Xlsx, options, AbortToken);

    private async Task<List<TabularRow>> _ReadAllAsync(ITabularRowReader reader)
    {
        var rows = new List<TabularRow>();
        await foreach (var row in reader.ReadRowsAsync(AbortToken))
        {
            rows.Add(row);
        }

        return rows;
    }

    private static ITabularReader _CreateReader() =>
        new ServiceCollection().AddHeadlessTabular().BuildServiceProvider().GetRequiredService<ITabularReader>();

    private static byte[] _Workbook(
        string rows,
        string sharedStrings = "",
        string afterSheetData = "",
        string workbookStart = "",
        string workbookEnd = "",
        string folder = "xl",
        int relationshipCount = 0,
        CompressionLevel compression = CompressionLevel.Fastest
    )
    {
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package = "http://schemas.openxmlformats.org/package/2006/relationships";

        var extraSheets = string.Concat(
            Enumerable
                .Range(0, relationshipCount)
                .Select(i => $"""<Relationship Id="x{i}" Type="{relationships}/worksheet" Target="s{i}.xml"/>""")
        );

        (string Name, string Content)[] parts =
        [
            ("[Content_Types].xml", "<Types/>"),
            (
                "_rels/.rels",
                $"""<Relationships xmlns="{package}"><Relationship Id="rId1" Type="{relationships}/officeDocument" Target="{folder}/workbook.xml"/></Relationships>"""
            ),
            (
                $"{folder}/workbook.xml",
                $"""<workbook xmlns="{main}" xmlns:r="{relationships}">{workbookStart}<sheets><sheet name="Sheet1" sheetId="1" r:id="rId1"/></sheets>{workbookEnd}</workbook>"""
            ),
            (
                $"{folder}/_rels/workbook.xml.rels",
                $"""<Relationships xmlns="{package}"><Relationship Id="rId1" Type="{relationships}/worksheet" Target="worksheets/sheet1.xml"/>{extraSheets}</Relationships>"""
            ),
            (
                "xl/styles.xml",
                $"""<styleSheet xmlns="{main}"><numFmts><numFmt numFmtId="164" formatCode="00000"/><mc:AlternateContent xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"><mc:Choice Requires="x16r2"><numFmt numFmtId="165" formatCode="dd/mm/yyyy"/></mc:Choice></mc:AlternateContent></numFmts><cellXfs><xf numFmtId="0"/><xf numFmtId="164"/><xf numFmtId="14"/><xf numFmtId="2"/><xf numFmtId="165"/></cellXfs></styleSheet>"""
            ),
            ($"{folder}/sharedStrings.xml", $"""<sst xmlns="{main}">{sharedStrings}</sst>"""),
            (
                "xl/worksheets/sheet1.xml",
                $"""<worksheet xmlns="{main}"><sheetData>{rows}</sheetData>{afterSheetData}</worksheet>"""
            ),
        ];

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in parts)
            {
                using var entry = zip.CreateEntry(name, compression).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        }

        return buffer.ToArray();
    }

    private sealed class ForwardOnlyStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }
}
