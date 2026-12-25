// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using AwesomeAssertions;
using Headless.Tabular;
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

        rows.Select(static r => (r.RowNumber, r.GetString(0))).Should().Equal((1, "a"), (3, "c"), (6, "f"));
        rowReader.Errors.Select(static e => e.RowNumber).Should().Equal(2, 4, 5);
    }

    [Theory]
    [InlineData("\n\nname,amount\n\na,1\n\n\"b\"x,2\n\r\nc,3\n\n", true, 2, 4, 6)]
    [InlineData("\na,1\n\n\"b\"x,2\nc,3\n", false, 2, 4, 5)]
    [InlineData("name,amount\n\"a\n\nz\",1\n\n\"b\"x,2\nc,3", true, 1, 3, 4)]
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
    [InlineData("a\tb\n1\t2\n\t\n", "a", "1", "")]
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
