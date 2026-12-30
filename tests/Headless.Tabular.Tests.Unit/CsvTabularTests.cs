// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Headless.Tabular;
using Headless.Tabular.Guards;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Tests;

public sealed class CsvTabularTests : TestBase
{
    private static (ITabularReader Reader, ITabularWriter Writer) _CreateServices(
        Action<TabularOptions>? configure = null
    )
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular(configure);
        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<ITabularReader>(), sp.GetRequiredService<ITabularWriter>());
    }

    private static (ITabularReader Reader, IXlsxWorkbookWriter WorkbookWriter) _CreateReaderAndWorkbookWriter()
    {
        var services = new ServiceCollection();
        services.AddHeadlessTabular();
        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<ITabularReader>(), sp.GetRequiredService<IXlsxWorkbookWriter>());
    }

    [Fact]
    public async Task should_refuse_windows_1256_bytes_with_coded_encoding_error_and_accept_utf8()
    {
        var (reader, _) = _CreateServices();

        // Windows-1256 bytes for Arabic "مرحبا" (not valid UTF-8): 0xE3 0xD1 0xCD 0xC8 0xC7
        byte[] win1256Bytes =
        [
            .. Encoding.ASCII.GetBytes("name,amount\n"),
            0xE3,
            0xD1,
            0xCD,
            0xC8,
            0xC7,
            (byte)',',
            (byte)'1',
            (byte)'0',
            (byte)'\n',
        ];
        await using var badStream = new MemoryStream(win1256Bytes);

        var act = async () =>
        {
            await using var r = await reader.OpenAsync(badStream, TabularFormat.Csv, cancellationToken: AbortToken);
            await foreach (var _ in r.ReadRowsAsync(AbortToken)) { }
        };

        var ex = await act.Should().ThrowAsync<TabularException>();
        ex.Which.Code.Should().Be(TabularErrors.Codes.TabularInvalidEncoding);

        // Same Arabic text saved as UTF-8 imports cleanly.
        var utf8Bytes = Encoding.UTF8.GetBytes("name,amount\nمرحبا,10\n");
        await using var goodStream = new MemoryStream(utf8Bytes);
        await using var rowReader = await reader.OpenAsync(
            goodStream,
            TabularFormat.Csv,
            cancellationToken: AbortToken
        );

        var rows = new List<TabularRow>();
        await foreach (var row in rowReader.ReadRowsAsync(AbortToken))
        {
            rows.Add(row);
        }

        rows.Should().ContainSingle();
        rows[0].GetString("name").Should().Be("مرحبا");
        rows[0].GetString("amount").Should().Be("10");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_number_malformed_and_good_rows_in_one_sequence(bool hasHeaderRow)
    {
        var (reader, _) = _CreateServices();
        var csv = (hasHeaderRow ? "name,amount\n" : "") + "a,1\n\"b\"x,2\nc,3\n\"d\"x,4\n\"e\"x,5\nf,6\n";
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        await using var rowReader = await reader.OpenAsync(
            stream,
            TabularFormat.Csv,
            new TabularReadOptions { HasHeaderRow = hasHeaderRow },
            AbortToken
        );

        var rows = await _ReadAllAsync(rowReader);
        var offset = hasHeaderRow ? 1 : 0;

        rows.Select(static r => (r.RowNumber, r.GetString(0)))
            .Should()
            .Equal((1 + offset, "a"), (3 + offset, "c"), (6 + offset, "f"));
        rowReader.Errors.Select(static e => e.RowNumber).Should().Equal(2 + offset, 4 + offset, 5 + offset);
    }

    [Theory]
    [InlineData("\n\nname,amount\n\na,1\n\n\"b\"x,2\n\r\nc,3\n\n", true, 5, 7, 9)]
    [InlineData("\na,1\n\n\"b\"x,2\nc,3\n", false, 2, 4, 5)]
    [InlineData("name,amount\n\"a\n\nz\",1\n\n\"b\"x,2\nc,3", true, 2, 4, 5)]
    public async Task should_count_blank_lines_in_row_numbers_and_not_in_the_row_limit(
        string csv,
        bool hasHeaderRow,
        int firstRow,
        int malformedRow,
        int lastRow
    )
    {
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        await using var rowReader = await reader.OpenAsync(
            stream,
            TabularFormat.Csv,
            new TabularReadOptions
            {
                HasHeaderRow = hasHeaderRow,
                Limits = new TabularLimitsOptions { MaxRows = 3 },
            },
            AbortToken
        );

        var rows = await _ReadAllAsync(rowReader);

        rowReader.Headers.Should().HaveCount(2);
        rows.Select(static r => r.RowNumber).Should().Equal(firstRow, lastRow);
        rows[^1].GetString(0).Should().Be("c");
        rowReader.Errors.Should().ContainSingle().Which.RowNumber.Should().Be(malformedRow);
    }

    [Fact]
    public async Task should_read_a_file_of_blank_lines_as_empty()
    {
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream("\n\n\n"u8.ToArray());
        await using var rowReader = await reader.OpenAsync(
            stream,
            TabularFormat.Csv,
            new TabularReadOptions(),
            AbortToken
        );

        (await _ReadAllAsync(rowReader)).Should().BeEmpty();
        rowReader.Errors.Should().BeEmpty();
        rowReader.Headers.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"\"\nAlice\nBob\n", "", "Alice", "Bob")]
    [InlineData("   \n \nname\nAlice\n   \nBob\n", "name", "Alice", "Bob")]
    public async Task should_tell_a_blank_line_from_an_empty_cell(
        string csv,
        string header,
        string firstCell,
        string lastCell
    )
    {
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        await using var rowReader = await reader.OpenAsync(
            stream,
            TabularFormat.Csv,
            new TabularReadOptions { TrimWhitespace = true },
            AbortToken
        );

        rowReader.Headers[0].Should().Be(header);
        (await _ReadAllAsync(rowReader)).Select(static r => r.GetString(0)).Should().Equal(firstCell, lastCell);
    }

    [Fact]
    public async Task should_skip_separator_only_padding_rows_when_skip_empty_rows_is_true_and_preserve_row_numbers_and_max_rows()
    {
        var (reader, _) = _CreateServices();

        // Trailing and middle comma-only / whitespace-only-cell padding rows are skipped, while physical row numbers
        // stay 1-based and skipped padding rows do not count toward MaxRows.
        const string csv = "sku,name,note\nA-1,Widget,ok\n,,\n , , \nB-2,Gadget,\n,,\n,,\n";
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv)))
        await using (
            var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions
                {
                    SkipEmptyRows = true,
                    TrimWhitespace = true,
                    Limits = new TabularLimitsOptions { MaxRows = 2 },
                },
                AbortToken
            )
        )
        {
            rowReader.Headers.Should().Equal("sku", "name", "note");
            var rows = await _ReadAllAsync(rowReader);
            rows.Select(static r => (r.RowNumber, r.GetString("sku"), r.GetString("name")))
                .Should()
                .Equal((2, "A-1", "Widget"), (5, "B-2", "Gadget"));
            rowReader.Errors.Should().BeEmpty();
        }

        // Without TrimWhitespace, pure empty separator rows (,,) are skipped, whereas whitespace cells (" , ") remain
        // non-empty data rows.
        const string untrimmedCsv = "sku,name\nA-1,Widget\n,\n , \nB-2,Gadget\n,\n";
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(untrimmedCsv)))
        await using (
            var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions { SkipEmptyRows = true, TrimWhitespace = false },
                AbortToken
            )
        )
        {
            var rows = await _ReadAllAsync(rowReader);
            rows.Select(static r => (r.RowNumber, r.GetString("sku"), r.GetString("name")))
                .Should()
                .Equal((2, "A-1", "Widget"), (4, " ", " "), (5, "B-2", "Gadget"));
        }

        // Tab-separated empty padding rows ("\t") are skipped under SkipEmptyRows = true and yielded under SkipEmptyRows = false.
        const string tsv = "a\tb\n1\t2\n\t\n3\t4\n";
        await using (var skipStream = new MemoryStream(Encoding.UTF8.GetBytes(tsv)))
        await using (
            var skipReader = await reader.OpenAsync(
                skipStream,
                TabularFormat.Csv,
                new TabularReadOptions { SkipEmptyRows = true, TrimWhitespace = true },
                AbortToken
            )
        )
        {
            var rows = await _ReadAllAsync(skipReader);
            rows.Select(static r => (r.RowNumber, r.GetString("a"))).Should().Equal((2, "1"), (4, "3"));
        }

        await using (var keepStream = new MemoryStream(Encoding.UTF8.GetBytes(tsv)))
        await using (
            var keepReader = await reader.OpenAsync(
                keepStream,
                TabularFormat.Csv,
                new TabularReadOptions { SkipEmptyRows = false, TrimWhitespace = true },
                AbortToken
            )
        )
        {
            var rows = await _ReadAllAsync(keepReader);
            rows.Select(static r => (r.RowNumber, r.GetString("a"))).Should().Equal((2, "1"), (3, ""), (4, "3"));
        }

        // HasHeaderRow = false also skips leading separator-only padding rows and preserves physical row numbers.
        const string noHeaderCsv = ",,\nA-1,Widget,ok\n,,\nB-2,Gadget,ok\n";
        await using (var noHeaderStream = new MemoryStream(Encoding.UTF8.GetBytes(noHeaderCsv)))
        await using (
            var noHeaderReader = await reader.OpenAsync(
                noHeaderStream,
                TabularFormat.Csv,
                new TabularReadOptions
                {
                    HasHeaderRow = false,
                    SkipEmptyRows = true,
                    Limits = new TabularLimitsOptions { MaxRows = 2 },
                },
                AbortToken
            )
        )
        {
            noHeaderReader.Headers.Should().Equal("Column1", "Column2", "Column3");
            var rows = await _ReadAllAsync(noHeaderReader);
            rows.Select(static r => (r.RowNumber, r.GetString(0))).Should().Equal((2, "A-1"), (4, "B-2"));
        }
    }

    [Theory]
    [InlineData("\"name\"x,amount\na,1\n")]
    [InlineData("\n\"name\"x,amount\na,1\n")]
    [InlineData("\"name\"x,amount\n")]
    public async Task should_refuse_a_malformed_header_instead_of_reading_the_next_row_as_one(string csv)
    {
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var act = async () =>
        {
            await using var _ = await reader.OpenAsync(stream, TabularFormat.Csv, cancellationToken: AbortToken);
        };

        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularErrors.Codes.TabularMalformedRecord);
    }

    [Theory]
    [InlineData("\"bad\"x,1\na,2\n", false)]
    [InlineData("name,amount\n\"a\"x,1\n\"b\"x,2\n", true)]
    [InlineData("\"a\"x,1\n\"b\"x,2\n", false)]
    public async Task should_count_malformed_records_toward_the_row_limit(string csv, bool hasHeaderRow)
    {
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));

        var act = async () =>
        {
            await using var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions
                {
                    HasHeaderRow = hasHeaderRow,
                    Limits = new TabularLimitsOptions { MaxRows = 1 },
                },
                AbortToken
            );
            await _ReadAllAsync(rowReader);
        };

        (await act.Should().ThrowAsync<TabularException>())
            .Which.Code.Should()
            .Be(TabularErrors.Codes.TabularRowLimitExceeded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_return_a_malformed_record_only_when_cell_values_are_included(bool includeCellValues)
    {
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("name,amount\n\"secret\"x,2\n"));
        await using var rowReader = await reader.OpenAsync(
            stream,
            TabularFormat.Csv,
            new TabularReadOptions { IncludeCellValues = includeCellValues },
            AbortToken
        );

        (await _ReadAllAsync(rowReader)).Should().BeEmpty();

        var error = rowReader.Errors.Should().ContainSingle().Subject;
        error.Message.Should().NotContain("secret");
        if (includeCellValues)
        {
            error.RawValue.Should().Contain("secret");
        }
        else
        {
            error.RawValue.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_accept_utf8_bom_utf16_bom_and_explicit_encoding()
    {
        var (reader, _) = _CreateServices();

        // UTF-8 with BOM
        var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        await using var s1 = new MemoryStream([.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes("col\nقيمة\n")]);
        await using (var r1 = await reader.OpenAsync(s1, TabularFormat.Csv, cancellationToken: AbortToken))
        {
            r1.Headers.Should().Equal("col");
            var rows = await _ReadAllAsync(r1);
            rows.Should().ContainSingle();
            rows[0].GetString("col").Should().Be("قيمة");
        }

        // UTF-16 LE with BOM
        var utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        await using var s2 = new MemoryStream([.. utf16Le.GetPreamble(), .. utf16Le.GetBytes("col\nقيمة\n")]);
        await using (var r2 = await reader.OpenAsync(s2, TabularFormat.Csv, cancellationToken: AbortToken))
        {
            r2.Headers.Should().Equal("col");
            var rows = await _ReadAllAsync(r2);
            rows.Should().ContainSingle();
            rows[0].GetString("col").Should().Be("قيمة");
        }

        // Explicit Latin-1 (ISO-8859-1) encoding works when explicitly passed; never guessed.
        var latin1 = Encoding.Latin1;
        await using var s3 = new MemoryStream(latin1.GetBytes("name\ncafé\n"));
        await using (
            var r3 = await reader.OpenAsync(
                s3,
                TabularFormat.Csv,
                new TabularReadOptions { Encoding = latin1 },
                AbortToken
            )
        )
        {
            var rows = await _ReadAllAsync(r3);
            rows.Should().ContainSingle();
            rows[0].GetString("name").Should().Be("café");
        }
    }

    [Fact]
    public async Task should_parse_decimal_comma_with_explicit_culture_independent_of_ambient_culture()
    {
        var (reader, _) = _CreateServices();

        // Semicolon-delimited CSV with decimal comma "1,5"
        var csv = "sku;price\nA1;1,5\n";
        var savedCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            var explicitCulture = CultureInfo.GetCultureInfo("de-DE");

            await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csv));
            await using var rowReader = await reader.OpenAsync(
                ms,
                TabularFormat.Csv,
                new TabularReadOptions { Culture = explicitCulture },
                AbortToken
            );

            var rows = await _ReadAllAsync(rowReader);
            rows.Should().ContainSingle();
            var parsed = decimal.Parse(rows[0].GetString("price")!, NumberStyles.Number, explicitCulture);
            parsed.Should().Be(1.5m);
        }
        finally
        {
            CultureInfo.CurrentCulture = savedCulture;
        }
    }

    [Fact]
    public async Task should_honor_sep_directive_and_sniff_semicolon_delimiter()
    {
        var (reader, _) = _CreateServices();

        var csvWithSep = "sep=;\na;b\n1;2\n";
        await using var ms = new MemoryStream(Encoding.UTF8.GetBytes(csvWithSep));
        await using var rowReader = await reader.OpenAsync(ms, TabularFormat.Csv, cancellationToken: AbortToken);

        rowReader.Headers.Should().Equal("a", "b");
        var rows = await _ReadAllAsync(rowReader);
        rows.Should().ContainSingle();
        rows[0].GetString("a").Should().Be("1");
        rows[0].GetString("b").Should().Be("2");
    }

    [Fact]
    public async Task should_escape_csv_formula_injection_by_default_without_mangling_negative_numbers()
    {
        var (_, writer) = _CreateServices();

        TabularColumn[] columns =
        [
            new() { Key = "note", Header = "Note" },
            new() { Key = "amount", Header = "Amount" },
        ];
        IReadOnlyList<TabularCellValue>[] rows =
        [
            ["=HYPERLINK(\"https://example.test\",\"click\")", -42.50m],
            ["+1+1", 100L],
            ["plain", 0m],
        ];

        await using var ms = new MemoryStream();
        await writer.WriteAsync(ms, TabularFormat.Csv, columns, rows, cancellationToken: AbortToken);

        var output = Encoding.UTF8.GetString(ms.ToArray());
        var lines = output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        lines.Should().HaveCount(4);
        lines[0].Should().Be("Note,Amount");
        lines[1].Should().StartWith("\"'=HYPERLINK");
        lines[1].Should().EndWith(",-42.50");
        lines[2].Should().Be("\"'+1+1\",100");
        lines[3].Should().Be("plain,0");
    }

    [Fact]
    public async Task should_enforce_byte_row_column_and_record_length_limits_and_reject_xls()
    {
        var (reader, _) = _CreateServices();

        // Legacy .xls OLE2 magic rejected
        byte[] xlsMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x00, 0x00];
        await using (var s = new MemoryStream(xlsMagic))
        {
            var act = () => reader.OpenAsync(s, TabularFormat.Csv, cancellationToken: AbortToken).AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularUnsupportedFormat);
        }

        // Byte limit
        await using (var s = new MemoryStream(Encoding.UTF8.GetBytes("a,b\n1234567890,1234567890\n")))
        {
            var act = () =>
                reader
                    .OpenAsync(
                        s,
                        TabularFormat.Csv,
                        new TabularReadOptions { Limits = new TabularLimitsOptions { MaxBytes = 10 } },
                        AbortToken
                    )
                    .AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularByteLimitExceeded);
        }

        // Row limit
        await using (var s = new MemoryStream(Encoding.UTF8.GetBytes("a\n1\n2\n3\n")))
        {
            await using var r = await reader.OpenAsync(
                s,
                TabularFormat.Csv,
                new TabularReadOptions { Limits = new TabularLimitsOptions { MaxRows = 2 } },
                AbortToken
            );
            var act = () => _ReadAllAsync(r);
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularRowLimitExceeded);
        }

        // Column limit
        await using (var s = new MemoryStream(Encoding.UTF8.GetBytes("a,b,c\n1,2,3\n")))
        {
            var act = () =>
                reader
                    .OpenAsync(
                        s,
                        TabularFormat.Csv,
                        new TabularReadOptions { Limits = new TabularLimitsOptions { MaxColumns = 2 } },
                        AbortToken
                    )
                    .AsTask();
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularColumnLimitExceeded);
        }

        // Record length limit
        await using (var s = new MemoryStream(Encoding.UTF8.GetBytes("a\n" + new string('x', 50) + "\n")))
        {
            await using var r = await reader.OpenAsync(
                s,
                TabularFormat.Csv,
                new TabularReadOptions { Limits = new TabularLimitsOptions { MaxRecordLength = 20 } },
                AbortToken
            );
            var act = () => _ReadAllAsync(r);
            var ex = await act.Should().ThrowAsync<TabularException>();
            ex.Which.Code.Should().Be(TabularErrors.Codes.TabularRecordLengthExceeded);
        }
    }

    [Theory]
    [InlineData(true, 0, null, "HeaderRowIndex must be at least 1.")]
    [InlineData(true, 1, 0, "StartRow must be at least 1.")]
    [InlineData(false, 1, 0, "StartRow must be at least 1.")]
    [InlineData(true, 2, 2, "StartRow must be greater than HeaderRowIndex.")]
    [InlineData(true, 3, 2, "StartRow must be greater than HeaderRowIndex.")]
    public async Task should_validate_header_row_index_and_start_row_like_xlsx(
        bool hasHeaderRow,
        int headerRowIndex,
        int? startRow,
        string expectedMessage
    )
    {
        var (reader, _) = _CreateServices();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes("a,b\n1,2\n"));

        var act = () =>
            reader
                .OpenAsync(
                    stream,
                    TabularFormat.Csv,
                    new TabularReadOptions
                    {
                        HasHeaderRow = hasHeaderRow,
                        HeaderRowIndex = headerRowIndex,
                        StartRow = startRow,
                    },
                    AbortToken
                )
                .AsTask();

        var ex = await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        ex.Which.ParamName.Should().Be("options");
        ex.Which.Message.Should().Contain(expectedMessage);
    }

    [Fact]
    public async Task should_honor_header_row_index_and_start_row_and_skip_pre_header_and_pre_start_malformed_rows()
    {
        var (reader, _) = _CreateServices();

        // Row 1: malformed above HeaderRowIndex -> skipped, counted, not reported
        // Row 2: title banner -> skipped
        // Row 3: blank at HeaderRowIndex -> skipped; header is first non-blank at or after HeaderRowIndex (row 4)
        // Row 4: header
        // Row 5: malformed between header and StartRow -> skipped and numbered as file row 5, not in Errors or MaxRows
        // Row 6: first yielded data row (RowNumber 6)
        // Row 7: malformed at >= StartRow -> RowNumber 7, in Errors, counted in MaxRows
        // Row 8: second yielded data row (RowNumber 8)
        var csv = "\"bad\"x,title\nBanner\n\nname,amount\n\"hint\"x,usd\na,1\n\"err\"x,2\nb,3\n";
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv)))
        await using (
            var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions
                {
                    HeaderRowIndex = 3,
                    StartRow = 6,
                    Limits = new TabularLimitsOptions { MaxRows = 3 },
                },
                AbortToken
            )
        )
        {
            rowReader.Headers.Should().Equal("name", "amount");
            var rows = await _ReadAllAsync(rowReader);
            rows.Select(static r => (r.RowNumber, r.GetString("name"), r.GetString("amount")))
                .Should()
                .Equal((6, "a", "1"), (8, "b", "3"));
            rowReader.Errors.Should().ContainSingle().Which.RowNumber.Should().Be(7);
        }

        // Without header row, StartRow skips and numbers rows before it.
        var noHeaderCsv = "\"bad\"x,1\nBanner\na,1\nb,2\n";
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(noHeaderCsv)))
        await using (
            var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions
                {
                    HasHeaderRow = false,
                    StartRow = 3,
                    Limits = new TabularLimitsOptions { MaxRows = 2 },
                },
                AbortToken
            )
        )
        {
            var rows = await _ReadAllAsync(rowReader);
            rows.Select(static r => (r.RowNumber, r.GetString(0))).Should().Equal((3, "a"), (4, "b"));
            rowReader.Errors.Should().BeEmpty();
        }

        // Malformed header at HeaderRowIndex still throws.
        var badHeaderCsv = "Banner\n\"name\"x,amount\na,1\n";
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(badHeaderCsv)))
        {
            var act = async () =>
            {
                await using var _ = await reader.OpenAsync(
                    stream,
                    TabularFormat.Csv,
                    new TabularReadOptions { HeaderRowIndex = 2 },
                    AbortToken
                );
            };
            (await act.Should().ThrowAsync<TabularException>())
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularMalformedRecord);
        }

        // An Excel sep= directive line sets the delimiter and is not counted as a row.
        var sepDirectiveCsv = "sep=;\nBanner\nname;amount\na;1\n";
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(sepDirectiveCsv)))
        await using (
            var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions { HeaderRowIndex = 2 },
                AbortToken
            )
        )
        {
            rowReader.Headers.Should().Equal("name", "amount");
            var rows = await _ReadAllAsync(rowReader);
            rows.Select(static r => (r.RowNumber, r.GetString("name"), r.GetString("amount")))
                .Should()
                .Equal((3, "a", "1"));
        }
    }

    [Fact]
    public async Task should_yield_blank_lines_as_empty_rows_and_count_them_toward_max_rows_when_skip_empty_rows_is_false()
    {
        var (reader, _) = _CreateServices();
        var csv = "name,amount\na,1\n\n   \nb,2\n";

        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv)))
        await using (
            var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions { SkipEmptyRows = false, TrimWhitespace = true },
                AbortToken
            )
        )
        {
            var rows = await _ReadAllAsync(rowReader);
            rows.Should().HaveCount(4);
            rows.Select(static r => r.RowNumber).Should().Equal(2, 3, 4, 5);
            rows[0].Values.Should().Equal("a", "1");
            rows[1].Values.Should().Equal(null, null);
            rows[2].Values.Should().Equal(null, null);
            rows[3].Values.Should().Equal("b", "2");
        }

        // Blank lines yielded under SkipEmptyRows = false count toward MaxRows.
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes("name,amount\na,1\n\nb,2\n")))
        await using (
            var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions
                {
                    SkipEmptyRows = false,
                    Limits = new TabularLimitsOptions { MaxRows = 2 },
                },
                AbortToken
            )
        )
        {
            var act = () => _ReadAllAsync(rowReader);
            (await act.Should().ThrowAsync<TabularException>())
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularRowLimitExceeded);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("||")]
    [InlineData(", ")]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\"")]
    public async Task should_reject_invalid_csv_delimiter_on_read_and_write(string delimiter)
    {
        var (reader, writer) = _CreateServices();

        await using (var readStream = new MemoryStream(Encoding.UTF8.GetBytes("a,b\n1,2\n")))
        {
            var readAct = () =>
                reader
                    .OpenAsync(
                        readStream,
                        TabularFormat.Csv,
                        new TabularReadOptions { Delimiter = delimiter },
                        AbortToken
                    )
                    .AsTask();
            await readAct.Should().ThrowAsync<ArgumentException>();
        }

        await using var writeStream = new MemoryStream();
        TabularColumn[] columns = [new() { Key = "a" }, new() { Key = "b" }];
        IReadOnlyList<TabularCellValue>[] rows =
        [
            ["1", "2"],
        ];

        var writeAct = () =>
            writer
                .WriteAsync(
                    writeStream,
                    TabularFormat.Csv,
                    columns,
                    rows,
                    new TabularWriteOptions { Delimiter = delimiter },
                    AbortToken
                )
                .AsTask();
        await writeAct.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_format_date_only_with_gregorian_calendar_regardless_of_culture()
    {
        var (_, writer) = _CreateServices();
        var arSa = CultureInfo.GetCultureInfo("ar-SA");
        var savedCulture = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = arSa;

            TabularColumn[] columns = [new() { Key = "date" }, new() { Key = "dt" }, new() { Key = "dto" }];
            IReadOnlyList<TabularCellValue>[] rows =
            [
                [
                    TabularCellValue.FromDate(new DateOnly(2026, 12, 21)),
                    TabularCellValue.FromDateTime(new DateTime(2026, 12, 21, 10, 30, 0, DateTimeKind.Utc)),
                    TabularCellValue.FromDateTimeOffset(new DateTimeOffset(2026, 12, 21, 10, 30, 0, TimeSpan.Zero)),
                ],
            ];

            await using var ms = new MemoryStream();
            await writer.WriteAsync(
                ms,
                TabularFormat.Csv,
                columns,
                rows,
                new TabularWriteOptions { Culture = arSa },
                AbortToken
            );

            var lines = Encoding
                .UTF8.GetString(ms.ToArray())
                .Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
            lines.Should().HaveCount(2);
            var fields = lines[1].Split(',');
            fields[0].Should().Be("2026-12-21");
            fields[1].Should().StartWith("2026-12-21T10:30:00");
            fields[2].Should().StartWith("2026-12-21T10:30:00");
        }
        finally
        {
            CultureInfo.CurrentCulture = savedCulture;
        }
    }

    [Fact]
    public async Task should_throw_tabular_byte_limit_exceeded_for_non_seekable_non_utf8_streams()
    {
        var (reader, _) = _CreateServices();
        var limits = new TabularLimitsOptions { MaxBytes = 16 };

        // UTF-16 LE with BOM on a non-seekable stream exceeding MaxBytes past the 8-byte peek.
        var utf16Le = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        var utf16Bytes = (byte[])[.. utf16Le.GetPreamble(), .. utf16Le.GetBytes("name,amount\nalpha,123456\n")];
        await using (var nonSeekable = new NonSeekableReadStream(utf16Bytes))
        {
            var act = async () =>
            {
                await using var rowReader = await reader.OpenAsync(
                    nonSeekable,
                    TabularFormat.Csv,
                    new TabularReadOptions { Limits = limits },
                    AbortToken
                );
                await _ReadAllAsync(rowReader);
            };
            (await act.Should().ThrowAsync<TabularException>())
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularByteLimitExceeded);
        }

        // Explicit Latin-1 encoding on a non-seekable stream exceeding MaxBytes past the 8-byte peek.
        var latin1Bytes = Encoding.Latin1.GetBytes("name,amount\ncafé,1234567890\n");
        await using (var nonSeekable = new NonSeekableReadStream(latin1Bytes))
        {
            var act = async () =>
            {
                await using var rowReader = await reader.OpenAsync(
                    nonSeekable,
                    TabularFormat.Csv,
                    new TabularReadOptions { Encoding = Encoding.Latin1, Limits = limits },
                    AbortToken
                );
                await _ReadAllAsync(rowReader);
            };
            (await act.Should().ThrowAsync<TabularException>())
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularByteLimitExceeded);
        }
    }

    [Fact]
    public async Task should_strip_bom_when_explicit_encoding_has_empty_preamble()
    {
        var (reader, _) = _CreateServices();

        // Explicit no-preamble UTF-8 reading a UTF-8 BOM file with a non-sniffed sep=: directive and quoted header.
        var utf8BomBytes = (byte[])[0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("sep=:\n\"a\":b\n1:2\n")];
        await using (var ms = new MemoryStream(utf8BomBytes))
        await using (
            var rowReader = await reader.OpenAsync(
                ms,
                TabularFormat.Csv,
                new TabularReadOptions { Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) },
                AbortToken
            )
        )
        {
            rowReader.Headers.Should().Equal("a", "b");
            var rows = await _ReadAllAsync(rowReader);
            rows.Should().ContainSingle();
            rows[0].GetString("a").Should().Be("1");
            rows[0].GetString("b").Should().Be("2");
        }

        await using (var msDirect = new MemoryStream(utf8BomBytes))
        await using (
            var prepared = await TabularEncodingGuard.PrepareAsync(
                msDirect,
                new TabularReadOptions { Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) },
                maxBytes: 1024,
                AbortToken
            )
        )
        {
            prepared.Stream!.ReadByte().Should().Be((byte)'s');
        }

        // Explicit no-preamble UTF-16 LE / BE and UTF-32 LE / BE reading matching BOM-prefixed CSVs.
        (Encoding WithBom, Encoding WithoutBom)[] encodings =
        [
            (new UnicodeEncoding(false, true), new UnicodeEncoding(false, false)),
            (new UnicodeEncoding(true, true), new UnicodeEncoding(true, false)),
            (new UTF32Encoding(false, true), new UTF32Encoding(false, false)),
            (new UTF32Encoding(true, true), new UTF32Encoding(true, false)),
        ];

        foreach (var (withBom, withoutBom) in encodings)
        {
            var bytes = (byte[])[.. withBom.GetPreamble(), .. withBom.GetBytes("sep=:\n\"name\":amount\nمرحبا:10\n")];
            await using var ms = new MemoryStream(bytes);
            await using var rowReader = await reader.OpenAsync(
                ms,
                TabularFormat.Csv,
                new TabularReadOptions { Encoding = withoutBom },
                AbortToken
            );

            rowReader.Headers.Should().Equal("name", "amount");
            var rows = await _ReadAllAsync(rowReader);
            rows.Should().ContainSingle();
            rows[0].GetString("name").Should().Be("مرحبا");
            rows[0].GetString("amount").Should().Be("10");

            // Also verify TabularEncodingGuard itself strips the BOM before handing bytes/chars to the reader.
            await using var msDirect = new MemoryStream(bytes);
            await using var prepared = await TabularEncodingGuard.PrepareAsync(
                msDirect,
                new TabularReadOptions { Encoding = withoutBom },
                maxBytes: 1024,
                AbortToken
            );
            var firstChar = (char)prepared.TextReader!.Read();
            firstChar.Should().Be('s');
        }
    }

    [Fact]
    public async Task should_not_flush_or_disable_eof_validation_on_zero_length_reads_in_strict_utf8_stream()
    {
        // 1. Sync: empty read mid-character must not flush decoder; empty read before EOF must not disable EOF check.
        var euroBytes = Encoding.UTF8.GetBytes("€"); // 0xE2, 0x82, 0xAC
        await using (var stream = new StrictUtf8ReadStream(new MemoryStream(euroBytes)))
        {
            var one = new byte[1];
            stream.Read(one.AsSpan()).Should().Be(1);
            stream.Read([]).Should().Be(0);

            var rest = new byte[2];
            stream.Read(rest.AsSpan()).Should().Be(2);
            stream.Read(one.AsSpan()).Should().Be(0);
        }

        byte[] truncatedUtf8 = [0x61, 0xE2];
        await using (var stream = new StrictUtf8ReadStream(new MemoryStream(truncatedUtf8)))
        {
            stream.Read([]).Should().Be(0);
            var buf = new byte[4];
            stream.Read(buf.AsSpan()).Should().Be(2);

            var actEof = () => stream.Read(buf.AsSpan());
            actEof
                .Should()
                .Throw<TabularException>()
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularInvalidEncoding);
        }

        // 2. Async: same checks through ReadAsync(Memory<byte>.Empty).
        await using (var stream = new StrictUtf8ReadStream(new MemoryStream(euroBytes)))
        {
            var one = new byte[1];
            (await stream.ReadAsync(one.AsMemory(), AbortToken)).Should().Be(1);
            (await stream.ReadAsync(Memory<byte>.Empty, AbortToken)).Should().Be(0);

            var rest = new byte[2];
            (await stream.ReadAsync(rest.AsMemory(), AbortToken)).Should().Be(2);
            (await stream.ReadAsync(one.AsMemory(), AbortToken)).Should().Be(0);
        }

        await using (var stream = new StrictUtf8ReadStream(new MemoryStream(truncatedUtf8)))
        {
            (await stream.ReadAsync(Memory<byte>.Empty, AbortToken)).Should().Be(0);
            var buf = new byte[4];
            (await stream.ReadAsync(buf.AsMemory(), AbortToken)).Should().Be(2);

            var actEof = () => stream.ReadAsync(buf.AsMemory(), AbortToken).AsTask();
            (await actEof.Should().ThrowAsync<TabularException>())
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularInvalidEncoding);
        }
    }

    [Fact]
    public async Task should_align_csv_and_xlsx_row_numbers_across_headers_blank_lines_and_custom_start_rows()
    {
        var (reader, workbookWriter) = _CreateReaderAndWorkbookWriter();

        async Task<(List<TabularRow> CsvRows, List<TabularRow> XlsxRows)> readPairAsync(
            string csv,
            IReadOnlyList<IReadOnlyList<TabularCellValue>> gridRows,
            TabularReadOptions options
        )
        {
            await using var xlsxStream = new MemoryStream();
            await workbookWriter.WriteAsync(
                xlsxStream,
                new XlsxWorkbookDocument
                {
                    Worksheets =
                    [
                        new XlsxWorksheetDefinition
                        {
                            Name = "Sheet1",
                            Rows = [.. gridRows.Select(static cells => XlsxRowDefinition.FromValues(cells))],
                        },
                    ],
                },
                AbortToken
            );
            xlsxStream.Position = 0;

            await using var csvStream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
            await using var csvReader = await reader.OpenAsync(csvStream, TabularFormat.Csv, options, AbortToken);
            await using var xlsxReader = await reader.OpenAsync(xlsxStream, TabularFormat.Xlsx, options, AbortToken);

            csvReader.Headers.Should().Equal(xlsxReader.Headers);
            return (await _ReadAllAsync(csvReader), await _ReadAllAsync(xlsxReader));
        }

        // 1. Standard 2-row table (header row = 1, first data row = 2).
        var (stdCsv, stdXlsx) = await readPairAsync(
            "sku,name\nA-1,Widget\n",
            [
                ["sku", "name"],
                ["A-1", "Widget"],
            ],
            new TabularReadOptions { HasHeaderRow = true }
        );
        stdCsv
            .Select(static r => (r.RowNumber, r.GetString("sku"), r.GetString("name")))
            .Should()
            .Equal((2, "A-1", "Widget"));
        stdXlsx
            .Select(static r => (r.RowNumber, r.GetString("sku"), r.GetString("name")))
            .Should()
            .Equal((2, "A-1", "Widget"));

        // 2. Without header row (first data row = 1).
        var (noHdrCsv, noHdrXlsx) = await readPairAsync(
            "A-1,Widget\nB-2,Gadget\n",
            [
                ["A-1", "Widget"],
                ["B-2", "Gadget"],
            ],
            new TabularReadOptions { HasHeaderRow = false }
        );
        noHdrCsv.Select(static r => r.RowNumber).Should().Equal(1, 2);
        noHdrXlsx.Select(static r => r.RowNumber).Should().Equal(1, 2);

        // 3. Banner + custom HeaderRowIndex + StartRow + blank lines (SkipEmptyRows = true and false).
        const string bandedCsv = "Title\nsku,name\nHint\nA-1,Widget\n\nB-2,Gadget\n";
        IReadOnlyList<IReadOnlyList<TabularCellValue>> bandedGrid =
        [
            ["Title"],
            ["sku", "name"],
            ["Hint"],
            ["A-1", "Widget"],
            [TabularCellValue.Empty, TabularCellValue.Empty],
            ["B-2", "Gadget"],
        ];

        var (skipBlankCsv, skipBlankXlsx) = await readPairAsync(
            bandedCsv,
            bandedGrid,
            new TabularReadOptions
            {
                HeaderRowIndex = 2,
                StartRow = 4,
                SkipEmptyRows = true,
            }
        );
        skipBlankCsv.Select(static r => (r.RowNumber, r.GetString("sku"))).Should().Equal((4, "A-1"), (6, "B-2"));
        skipBlankXlsx.Select(static r => (r.RowNumber, r.GetString("sku"))).Should().Equal((4, "A-1"), (6, "B-2"));

        var (keepBlankCsv, keepBlankXlsx) = await readPairAsync(
            bandedCsv,
            bandedGrid,
            new TabularReadOptions
            {
                HeaderRowIndex = 2,
                StartRow = 4,
                SkipEmptyRows = false,
            }
        );
        keepBlankCsv.Select(static r => r.RowNumber).Should().Equal(4, 5, 6);
        keepBlankXlsx.Select(static r => r.RowNumber).Should().Equal(4, 5, 6);
    }

    [Fact]
    public async Task should_keep_stray_quotes_in_unquoted_fields_under_lenient_quote_mode_while_rejecting_broken_quoted_fields()
    {
        var (reader, _) = _CreateServices();
        const string strayQuoteCsv = "sku,address\r\nA-1,Apt 5\"\r\nA-2,12\" pipe\r\nA-3,\"Quoted, \"\"val\"\"\"\r\n";

        // Default strict mode rejects rows with stray unescaped quotes as g:tabular_malformed_record.
        await using (var strictStream = new MemoryStream(Encoding.UTF8.GetBytes(strayQuoteCsv)))
        await using (
            var strictReader = await reader.OpenAsync(strictStream, TabularFormat.Csv, cancellationToken: AbortToken)
        )
        {
            var strictRows = await _ReadAllAsync(strictReader);
            strictRows
                .Select(static r => (r.RowNumber, r.GetString("sku"), r.GetString("address")))
                .Should()
                .Equal((4, "A-3", "Quoted, \"val\""));
            strictReader
                .Errors.Select(static e => (e.RowNumber, e.Code))
                .Should()
                .Equal(
                    (2, TabularErrors.Codes.TabularMalformedRecord),
                    (3, TabularErrors.Codes.TabularMalformedRecord)
                );
        }

        // Lenient mode keeps stray unescaped quotes in unquoted fields as literal text with zero errors.
        await using (var lenientStream = new MemoryStream(Encoding.UTF8.GetBytes(strayQuoteCsv)))
        await using (
            var lenientReader = await reader.OpenAsync(
                lenientStream,
                TabularFormat.Csv,
                new TabularReadOptions { QuoteMode = TabularQuoteMode.Lenient },
                AbortToken
            )
        )
        {
            var lenientRows = await _ReadAllAsync(lenientReader);
            lenientRows
                .Select(static r => (r.RowNumber, r.GetString("sku"), r.GetString("address")))
                .Should()
                .Equal((2, "A-1", "Apt 5\""), (3, "A-2", "12\" pipe"), (4, "A-3", "Quoted, \"val\""));
            lenientReader.Errors.Should().BeEmpty();
        }

        // Lenient mode accepts stray quotes in headers, empty fields, escaped quotes, and TrimWhitespace + multiline quoted fields.
        const string headerAndMultilineCsv =
            "sku,size \"in\",note,tail\nA-1, 5\" x 10\" , \"line1\nline2\" ,ok\n,5\" x 10,\"a\"\"b\"  ,end\nA-3,5\" x 10,\"ok\"  x,bad\n";
        await using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(headerAndMultilineCsv)))
        await using (
            var rowReader = await reader.OpenAsync(
                stream,
                TabularFormat.Csv,
                new TabularReadOptions { QuoteMode = TabularQuoteMode.Lenient, TrimWhitespace = true },
                AbortToken
            )
        )
        {
            rowReader.Headers.Should().Equal("sku", "size \"in\"", "note", "tail");
            var rows = await _ReadAllAsync(rowReader);
            rows.Select(static r => (r.RowNumber, r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)))
                .Should()
                .Equal((2, "A-1", "5\" x 10\"", "line1\nline2", "ok"), (3, "", "5\" x 10", "a\"b", "end"));
            rowReader
                .Errors.Select(static e => (e.RowNumber, e.Code))
                .Should()
                .Equal((4, TabularErrors.Codes.TabularMalformedRecord));
        }

        // Lenient mode still rejects text after a closing quote, unterminated quotes, and compound rows carrying both.
        const string brokenQuotedCsv =
            "\"pre\"x,banner\nsku,note\n\"hint\"x,skip\nA-1,Apt 5\"\nA-2,\"bad\"x\nA-3,Apt 5\",\"bad\"x\nA-4,ok\nA-5,Apt 5\",\"unterminated\nA-6,swallowed\n";
        await using (var brokenStream = new MemoryStream(Encoding.UTF8.GetBytes(brokenQuotedCsv)))
        await using (
            var brokenReader = await reader.OpenAsync(
                brokenStream,
                TabularFormat.Csv,
                new TabularReadOptions
                {
                    QuoteMode = TabularQuoteMode.Lenient,
                    HeaderRowIndex = 2,
                    StartRow = 4,
                },
                AbortToken
            )
        )
        {
            var rows = await _ReadAllAsync(brokenReader);
            rows.Select(static r => (r.RowNumber, r.GetString("sku"), r.GetString("note")))
                .Should()
                .Equal((4, "A-1", "Apt 5\""), (7, "A-4", "ok"));
            brokenReader
                .Errors.Select(static e => (e.RowNumber, e.Code))
                .Should()
                .Equal(
                    (5, TabularErrors.Codes.TabularMalformedRecord),
                    (6, TabularErrors.Codes.TabularMalformedRecord),
                    (8, TabularErrors.Codes.TabularMalformedRecord)
                );
        }

        // Malformed quoted header still throws under lenient mode.
        await using (var badHeaderStream = new MemoryStream(Encoding.UTF8.GetBytes("\"sku\"x,address\nA-1,ok\n")))
        {
            var actBadHeader = async () =>
            {
                await using var _ = await reader.OpenAsync(
                    badHeaderStream,
                    TabularFormat.Csv,
                    new TabularReadOptions { QuoteMode = TabularQuoteMode.Lenient },
                    AbortToken
                );
            };
            (await actBadHeader.Should().ThrowAsync<TabularException>())
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularMalformedRecord);
        }

        // Undefined QuoteMode enum value is rejected.
        await using var invalidEnumStream = new MemoryStream(Encoding.UTF8.GetBytes("sku\nA-1\n"));
        var actInvalid = () =>
            reader
                .OpenAsync(
                    invalidEnumStream,
                    TabularFormat.Csv,
                    new TabularReadOptions { QuoteMode = (TabularQuoteMode)99 },
                    AbortToken
                )
                .AsTask();
        await actInvalid.Should().ThrowAsync<ArgumentException>();
    }

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = data.Length - _position;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(remaining, buffer.Length);
            data.AsSpan(_position, toCopy).CopyTo(buffer);
            _position += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async Task<List<TabularRow>> _ReadAllAsync(ITabularRowReader rowReader)
    {
        var list = new List<TabularRow>();
        await foreach (var row in rowReader.ReadRowsAsync(AbortToken))
        {
            list.Add(row);
        }

        return list;
    }
}
