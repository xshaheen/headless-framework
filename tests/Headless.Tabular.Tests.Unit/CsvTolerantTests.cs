// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Tabular;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class CsvTolerantTests : TestBase
{
    [Theory]
    [InlineData("A,\"12\"x", new[] { "A", "12x" })]
    [InlineData("B,\"open", new[] { "B", "open" })]
    [InlineData("\"a\"\"b\",c", new[] { "a\"b", "c" })]
    [InlineData("\"a\"b\"c\",d", new[] { "ab\"c\"", "d" })]
    [InlineData("5\" pipe,x", new[] { "5\" pipe", "x" })]
    [InlineData(" \"a\",b", new[] { " \"a\"", "b" })]
    [InlineData("\"a\r\nb\",c", new[] { "a\r\nb", "c" })]
    [InlineData("a,", new[] { "a", "" })]
    [InlineData("\"", new[] { "" })]
    [InlineData("\"a\"\"", new[] { "a\"" })]
    public async Task should_read_malformed_quotes_like_python_csv_without_strict(string text, string[] expected)
    {
        await using var reader = await _OpenAsync(text, _Raw(hasHeaderRow: false));

        var row = (await _ReadAllAsync(reader)).Should().ContainSingle().Which;

        row.Values.Should().Equal(expected);
        row.FieldCount.Should().Be(expected.Length);
        reader.Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("a,b\n1,2\n3,4\n")]
    [InlineData("a,b\r\n1,2\r\n3,4\r\n")]
    [InlineData("a,b\r1,2\r3,4\r")]
    [InlineData("a,b\n1,2\n3,4")]
    [InlineData("a,b\n\n1,2\n\n\n3,4\n\n")]
    [InlineData("\n\r\na,b\n1,2\n")]
    [InlineData("a,b\r\n\"line\r\nbreak\",2\n\"open\r\n\n,x")]
    [InlineData("sep=;\r\na;b\r\n1;2\r\n")]
    [InlineData("a,b\n1,\"2\"x\n,,\n")]
    [InlineData("\n\n")]
    [InlineData("")]
    public async Task should_rebuild_the_file_from_the_raw_records(string text)
    {
        foreach (var skipEmptyRows in new[] { false, true })
        {
            foreach (var hasHeaderRow in new[] { false, true })
            {
                await using var reader = await _OpenAsync(text, _Raw(hasHeaderRow, skipEmptyRows));
                var rows = await _ReadAllAsync(reader);

                var rebuilt = string.Concat(
                    rows.Select(static row => row.RawRecord!.Text)
                        .Prepend(reader.CsvSource!.HeaderRecord?.Text)
                        .Append(reader.CsvSource.TrailingText)
                );

                rebuilt.Should().Be(text);
            }
        }
    }

    [Fact]
    public async Task should_rebuild_the_file_when_rows_above_and_below_the_header_are_skipped()
    {
        const string text = "title\n\nname,qty\nunits,kg\nA,1\n";
        var options = new TabularReadOptions
        {
            QuoteMode = TabularQuoteMode.Tolerant,
            IncludeRawRecords = true,
            HeaderRowIndex = 3,
            StartRow = 5,
        };

        await using var reader = await _OpenAsync(text, options);
        var row = (await _ReadAllAsync(reader)).Should().ContainSingle().Which;

        var header = reader.CsvSource!.HeaderRecord!;
        header.Text.Should().Be("title\n\nname,qty\n");
        header.Text[header.RecordStart..].Should().Be("name,qty\n");
        row.RowNumber.Should().Be(5);
        row.RawRecord!.Text.Should().Be("units,kg\nA,1\n");
        row.RawRecord.Text[row.RawRecord.RecordStart..].Should().Be("A,1\n");
        reader.CsvSource.TrailingText.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_where_each_field_ends_in_the_raw_record()
    {
        await using var reader = await _OpenAsync("\"a,\"\"b\"x,,c\r\n\n", _Raw(hasHeaderRow: false));

        var rows = await _ReadAllAsync(reader);

        var record = rows[0].RawRecord!;
        record.FieldEnds.Should().Equal(8, 9, 11);
        record.Text[..8].Should().Be("\"a,\"\"b\"x");
        record.Text[record.FieldEnds[^1]..].Should().Be("\r\n");
        rows[1].FieldCount.Should().Be(0);
        rows[1].RawRecord!.FieldEnds.Should().BeEmpty();
    }

    [Fact]
    public async Task should_read_records_that_cross_the_read_buffer()
    {
        var longField = new string('x', 40_000);
        // The carriage return is the last char of the first 16,384, so its line feed arrives with the next block.
        var padded = new string('y', 16_383);
        var text = $"{padded}\r\n\"{longField}\"\"\",b\r\n";

        await using var reader = await _OpenAsync(text, _Raw(hasHeaderRow: false));
        var rows = await _ReadAllAsync(reader);

        rows.Should().HaveCount(2);
        rows[0].RawRecord!.Text.Should().Be(padded + "\r\n");
        rows[1].Values.Should().Equal(longField + "\"", "b");
    }

    [Fact]
    public async Task should_keep_row_numbers_and_skip_rules_of_the_other_quote_modes()
    {
        const string text = "name , qty\n\n A,1 \n,,\n  \nB,2\n";

        var results = new List<object>();
        foreach (var mode in new[] { TabularQuoteMode.Strict, TabularQuoteMode.Tolerant })
        {
            foreach (var skipEmptyRows in new[] { false, true })
            {
                var options = new TabularReadOptions
                {
                    QuoteMode = mode,
                    TrimWhitespace = true,
                    SkipEmptyRows = skipEmptyRows,
                };
                await using var reader = await _OpenAsync(text, options);
                var rows = await _ReadAllAsync(reader);
                results.Add(
                    new
                    {
                        reader.Headers,
                        Rows = rows.Select(static row => new
                            {
                                row.RowNumber,
                                row.Values,
                                row.FieldCount,
                                Quantity = row.GetString("QTY"),
                            })
                            .ToList(),
                    }
                );
            }
        }

        results[2].Should().BeEquivalentTo(results[0], static o => o.WithStrictOrdering());
        results[3].Should().BeEquivalentTo(results[1], static o => o.WithStrictOrdering());
    }

    [Fact]
    public async Task should_describe_the_csv_source_in_every_quote_mode()
    {
        foreach (var mode in Enum.GetValues<TabularQuoteMode>())
        {
            var options = new TabularReadOptions { QuoteMode = mode };

            await using var utf8 = await _OpenAsync("a;b\n1;2\n", options);
            utf8.CsvSource!.Encoding.WebName.Should().Be("utf-8");
            utf8.CsvSource.HasByteOrderMark.Should().BeFalse();
            utf8.CsvSource.Delimiter.Should().Be(';');
            utf8.CsvSource.HeaderRecord.Should().BeNull();

            byte[] utf16Bytes = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("sep=|\na|b\n1|2\n")];
            var reader = _CreateReader();
            await using var utf16 = await reader.OpenAsync(
                new MemoryStream(utf16Bytes),
                TabularFormat.Csv,
                options,
                AbortToken
            );
            utf16.CsvSource!.Encoding.WebName.Should().Be("utf-16");
            utf16.CsvSource.HasByteOrderMark.Should().BeTrue();
            utf16.CsvSource.Delimiter.Should().Be('|');
            utf16.Headers.Should().Equal("a", "b");
            (await _ReadAllAsync(utf16)).Should().ContainSingle().Which.Values.Should().Equal("1", "2");
            utf16.CsvSource.TrailingText.Should().BeNull();
        }
    }

    [Theory]
    [InlineData("sep=;\na;b\n", null, ';', new[] { "a", "b" })]
    [InlineData("SEP=;", null, ';', new string[0])]
    [InlineData("sep=;\na,b\n", ",", ',', new[] { "sep=;" })]
    [InlineData("sep=;x\n", null, ';', new[] { "sep=", "x" })]
    [InlineData("a\tb\n", null, '\t', new[] { "a", "b" })]
    [InlineData("a b\n", " ", ' ', new[] { "a", "b" })]
    public async Task should_resolve_the_delimiter_like_the_other_quote_modes(
        string text,
        string? requested,
        char expectedDelimiter,
        string[] expectedHeaders
    )
    {
        foreach (var mode in new[] { TabularQuoteMode.Strict, TabularQuoteMode.Tolerant })
        {
            var options = new TabularReadOptions { QuoteMode = mode, Delimiter = requested };
            await using var reader = await _OpenAsync(text, options);

            reader.Headers.Should().Equal(expectedHeaders);
            reader.CsvSource!.Delimiter.Should().Be(expectedDelimiter);
        }
    }

    [Theory]
    [InlineData(TabularQuoteMode.Strict)]
    [InlineData(TabularQuoteMode.Lenient)]
    public async Task should_refuse_raw_records_in_a_mode_that_drops_records(TabularQuoteMode mode)
    {
        var act = async () =>
            await _OpenAsync("a\n", new TabularReadOptions { QuoteMode = mode, IncludeRawRecords = true });

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task should_enforce_limits_in_tolerant_mode()
    {
        (string Text, TabularLimitsOptions Limits, string Code, int? RowNumber)[] cases =
        [
            ("a\n1\n2\n", new() { MaxRows = 1 }, TabularErrors.Codes.TabularRowLimitExceeded, null),
            ("a\n1,2,3\n", new() { MaxColumns = 2 }, TabularErrors.Codes.TabularColumnLimitExceeded, 2),
            ("a,b,c\n", new() { MaxColumns = 2 }, TabularErrors.Codes.TabularColumnLimitExceeded, 1),
            ("a\n\"open\n1\n2\n3\n", new() { MaxRecordLength = 8 }, TabularErrors.Codes.TabularRecordLengthExceeded, 2),
            ("a\n1234567890\n", new() { MaxBytes = 5 }, TabularErrors.Codes.TabularByteLimitExceeded, null),
        ];

        foreach (var (text, limits, code, rowNumber) in cases)
        {
            var act = async () =>
            {
                await using var reader = await _OpenAsync(
                    text,
                    new TabularReadOptions { QuoteMode = TabularQuoteMode.Tolerant, Limits = limits }
                );
                await _ReadAllAsync(reader);
            };

            var exception = (await act.Should().ThrowAsync<TabularException>()).Which;
            exception.Code.Should().Be(code);
            exception.RowNumber.Should().Be(rowNumber);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(40_000)]
    public async Task should_reject_invalid_bytes_in_tolerant_mode(int position)
    {
        var options = new TabularReadOptions { QuoteMode = TabularQuoteMode.Tolerant };
        byte[][] inputs =
        [
            [.. Encoding.UTF8.GetBytes("a\n" + new string('x', position)), 0xFF, 0x0A],
            [
                .. Encoding.Unicode.GetPreamble(),
                .. Encoding.Unicode.GetBytes("a\n" + new string('x', position)),
                0x00,
                0xDC,
            ],
        ];

        foreach (var input in inputs)
        {
            var act = async () =>
            {
                await using var reader = await _CreateReader()
                    .OpenAsync(new MemoryStream(input), TabularFormat.Csv, options, AbortToken);
                await _ReadAllAsync(reader);
            };

            (await act.Should().ThrowAsync<TabularException>())
                .Which.Code.Should()
                .Be(TabularErrors.Codes.TabularInvalidEncoding);
        }
    }

    [Fact]
    public async Task should_stop_at_the_column_limit_without_reading_the_rest_of_the_record()
    {
        var row = new StringBuilder("a,b\n").Insert(4, "x,", 10_000_000).ToString();

        var (rows, exception, bytesRead) = await _ReadUntilFailureAsync(Encoding.UTF8.GetBytes(row), _Bounded());

        rows.Should().ContainSingle().Which.Values.Should().Equal("a", "b");
        exception.Code.Should().Be(TabularErrors.Codes.TabularColumnLimitExceeded);
        exception.RowNumber.Should().Be(2);
        bytesRead.Should().BeLessThan(100_000);
    }

    [Fact]
    public async Task should_stop_at_the_field_limit_when_a_quote_never_closes()
    {
        var input = Encoding.UTF8.GetBytes("a,b\n1,\"" + new string('x', 20_000_000));

        var (rows, exception, bytesRead) = await _ReadUntilFailureAsync(input, _Bounded(maxFieldLength: 1_000));

        rows.Should().ContainSingle().Which.Values.Should().Equal("a", "b");
        exception.Code.Should().Be(TabularErrors.Codes.TabularFieldLengthExceeded);
        exception.RowNumber.Should().Be(2);
        bytesRead.Should().BeLessThan(100_000);
    }

    [Fact]
    public async Task should_return_a_row_of_fields_that_exceed_the_field_limit_only_together()
    {
        // Each value is exactly at the limit, and the quotes around it do not count.
        var field = new string('x', 998) + "\"\"y";
        var text = string.Join(',', Enumerable.Repeat($"\"{field}\"", 200));
        var options = new TabularReadOptions
        {
            QuoteMode = TabularQuoteMode.Tolerant,
            HasHeaderRow = false,
            Limits = new TabularLimitsOptions { MaxFieldLength = 1_000 },
        };

        await using var reader = await _OpenAsync(text, options);
        var row = (await _ReadAllAsync(reader)).Should().ContainSingle().Which;

        row.Values.Should().HaveCount(200).And.OnlyContain(static value => value!.Length == 1_000);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("\"12345\"")]
    [InlineData("\"12\"345")]
    [InlineData("\"123\"\"4\"")]
    public async Task should_refuse_a_field_over_the_limit_in_every_form(string field)
    {
        var (rows, exception, _) = await _ReadUntilFailureAsync(
            Encoding.UTF8.GetBytes($"1234,1234\n1,{field}\n"),
            _Bounded(maxFieldLength: 4)
        );

        rows.Should().ContainSingle();
        exception.Code.Should().Be(TabularErrors.Codes.TabularFieldLengthExceeded);
        exception.RowNumber.Should().Be(2);
    }

    [Theory]
    [InlineData(TabularQuoteMode.Strict, true)]
    [InlineData(TabularQuoteMode.Strict, false)]
    [InlineData(TabularQuoteMode.Lenient, true)]
    [InlineData(TabularQuoteMode.Lenient, false)]
    [InlineData(TabularQuoteMode.Tolerant, true)]
    [InlineData(TabularQuoteMode.Tolerant, false)]
    public async Task should_enforce_the_field_limit_in_every_quote_mode(TabularQuoteMode mode, bool hasHeaderRow)
    {
        foreach (var (text, rowNumber) in new[] { ("12345,b\n", 1), ("a,b\n1,2\n3,12345\n", 3) })
        {
            var options = new TabularReadOptions
            {
                QuoteMode = mode,
                HasHeaderRow = hasHeaderRow,
                Limits = new TabularLimitsOptions { MaxFieldLength = 4 },
            };

            var (_, exception, _) = await _ReadUntilFailureAsync(Encoding.UTF8.GetBytes(text), options);

            exception.Code.Should().Be(TabularErrors.Codes.TabularFieldLengthExceeded);
            exception.RowNumber.Should().Be(rowNumber);
        }
    }

    [Fact]
    public async Task should_not_apply_the_column_limit_to_skipped_rows()
    {
        var options = new TabularReadOptions
        {
            QuoteMode = TabularQuoteMode.Tolerant,
            HeaderRowIndex = 2,
            StartRow = 4,
            Limits = new TabularLimitsOptions { MaxColumns = 2 },
        };

        await using var reader = await _OpenAsync("t,i,t,l,e\na,b\nu,n,i,t\n1,2\n", options);

        reader.Headers.Should().Equal("a", "b");
        (await _ReadAllAsync(reader)).Should().ContainSingle().Which.Values.Should().Equal("1", "2");
    }

    [Fact]
    public async Task should_return_the_rows_before_an_invalid_byte_and_report_its_row()
    {
        var manyRows = string.Concat(Enumerable.Repeat("1,2\n", 20_000));
        (string Before, int GoodRows, int RowNumber)[] cases =
        [
            ("", 0, 1),
            ("a,b\n1,2\n3,", 2, 3),
            ("a,b\r1,2\r", 2, 3),
            (manyRows, 20_000, 20_001),
            ("a,b\n1,\"first\nsecond\n", 1, 2),
            ("a,b\n1,\"" + new string('\n', 40_000), 1, 2),
        ];

        // 0xFF is never valid in UTF-8, and a low surrogate without a high one is never valid in UTF-16.
        (Encoding Encoding, byte[] Invalid)[] encodings = [(Encoding.UTF8, [0xFF]), (Encoding.Unicode, [0x00, 0xDC])];
        foreach (var (encoding, invalid) in encodings)
        {
            foreach (var (before, goodRows, rowNumber) in cases)
            {
                byte[] input =
                [
                    .. encoding.GetPreamble(),
                    .. encoding.GetBytes(before),
                    .. invalid,
                    .. encoding.GetBytes("\n5,6\n"),
                ];

                var (rows, exception, _) = await _ReadUntilFailureAsync(input, _Bounded());

                rows.Should().HaveCount(goodRows);
                exception.Code.Should().Be(TabularErrors.Codes.TabularInvalidEncoding);
                exception.RowNumber.Should().Be(rowNumber);
            }
        }
    }

    [Fact]
    public async Task should_report_the_row_of_a_character_cut_off_at_the_end_of_the_file()
    {
        byte[] input = [.. "a,b\n1,2\n3,"u8, 0xD8];

        var (rows, exception, _) = await _ReadUntilFailureAsync(input, _Bounded());

        rows.Should().HaveCount(2);
        exception.Code.Should().Be(TabularErrors.Codes.TabularInvalidEncoding);
        exception.RowNumber.Should().Be(3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task should_decode_characters_split_between_stream_reads(int bytesPerRead)
    {
        const string text = "اسم,😀\n\"قيمة\",é\n";
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Unicode })
        {
            await using var stream = new CountingStream(
                [.. encoding.GetPreamble(), .. encoding.GetBytes(text)],
                bytesPerRead
            );
            await using var reader = await _CreateReader().OpenAsync(stream, TabularFormat.Csv, _Bounded(), AbortToken);

            var rows = await _ReadAllAsync(reader);

            rows.Should().HaveCount(2);
            rows[0].Values.Should().Equal("اسم", "😀");
            rows[1].Values.Should().Equal("قيمة", "é");
        }
    }

    [Theory]
    [InlineData(932, new byte[] { 0x81, 0x20 })]
    [InlineData(54936, new byte[] { 0xFF })]
    // Switches to the two-byte character set, then names a character the set does not hold.
    [InlineData(50220, new byte[] { 0x1B, 0x24, 0x42, 0x7E, 0x7E })]
    public async Task should_decode_legacy_code_pages_split_between_reads_and_report_an_invalid_byte(
        int codePage,
        byte[] invalid
    )
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage)!;
        var options = new TabularReadOptions
        {
            QuoteMode = TabularQuoteMode.Tolerant,
            HasHeaderRow = false,
            Encoding = encoding,
        };

        foreach (var bytesPerRead in new[] { 1, 3, int.MaxValue })
        {
            byte[] input = [.. encoding.GetBytes("日本,語\n\"本日\",x\n1,"), .. invalid, .. "\n5,6\n"u8];

            var (rows, exception, _) = await _ReadUntilFailureAsync(input, options, bytesPerRead);

            rows.Should().HaveCount(2);
            rows[0].Values.Should().Equal("日本", "語");
            rows[1].Values.Should().Equal("本日", "x");
            exception.Code.Should().Be(TabularErrors.Codes.TabularInvalidEncoding);
            exception.RowNumber.Should().Be(3);
        }
    }

    [Fact]
    public async Task should_fail_the_same_way_when_read_again_after_a_failure()
    {
        byte[][] inputs =
        [
            [.. "a,b\n1,2,3,4\n5,6\n"u8],
            [.. "a,b\n1,"u8, 0xFF, .. "\n5,6\n"u8],
        ];

        foreach (var input in inputs)
        {
            await using var reader = await _CreateReader()
                .OpenAsync(new MemoryStream(input), TabularFormat.Csv, _Bounded(), AbortToken);
            var act = async () => await _ReadAllAsync(reader);

            var first = (await act.Should().ThrowAsync<TabularException>()).Which;
            var second = (await act.Should().ThrowAsync<TabularException>()).Which;

            first.RowNumber.Should().Be(2);
            second.Should().BeSameAs(first);
        }
    }

    [Fact]
    public async Task should_count_trimmed_whitespace_against_the_field_limit()
    {
        var options = new TabularReadOptions
        {
            QuoteMode = TabularQuoteMode.Tolerant,
            TrimWhitespace = true,
            Limits = new TabularLimitsOptions { MaxFieldLength = 4 },
        };

        var (_, exception, _) = await _ReadUntilFailureAsync("a\n   b   \n"u8.ToArray(), options);

        exception.Code.Should().Be(TabularErrors.Codes.TabularFieldLengthExceeded);
        exception.RowNumber.Should().Be(2);
    }

    private static TabularReadOptions _Bounded(int? maxFieldLength = null) =>
        new()
        {
            QuoteMode = TabularQuoteMode.Tolerant,
            HasHeaderRow = false,
            SkipEmptyRows = false,
            Delimiter = ",",
            Limits = new TabularLimitsOptions
            {
                MaxColumns = 3,
                MaxRecordLength = 64 * 1024 * 1024,
                MaxFieldLength = maxFieldLength,
            },
        };

    private async Task<(List<TabularRow> Rows, TabularException Exception, long BytesRead)> _ReadUntilFailureAsync(
        byte[] input,
        TabularReadOptions options,
        int bytesPerRead = int.MaxValue
    )
    {
        await using var stream = new CountingStream(input, bytesPerRead);
        var rows = new List<TabularRow>();

        var act = async () =>
        {
            await using var reader = await _CreateReader().OpenAsync(stream, TabularFormat.Csv, options, AbortToken);
            await foreach (var row in reader.ReadRowsAsync(AbortToken))
            {
                rows.Add(row);
            }
        };

        var exception = (await act.Should().ThrowAsync<TabularException>()).Which;

        return (rows, exception, stream.BytesRead);
    }

    private static TabularReadOptions _Raw(bool hasHeaderRow, bool skipEmptyRows = false) =>
        new()
        {
            QuoteMode = TabularQuoteMode.Tolerant,
            IncludeRawRecords = true,
            HasHeaderRow = hasHeaderRow,
            SkipEmptyRows = skipEmptyRows,
        };

    private ValueTask<ITabularRowReader> _OpenAsync(string text, TabularReadOptions options) =>
        _CreateReader()
            .OpenAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), TabularFormat.Csv, options, AbortToken);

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

    /// <summary>Counts the bytes it hands out, at most <c>bytesPerRead</c> at a time.</summary>
    private sealed class CountingStream(byte[] content, int bytesPerRead = int.MaxValue) : MemoryStream(content)
    {
        public long BytesRead { get; private set; }

        // Every other read of a derived MemoryStream ends here.
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = base.Read(buffer, offset, Math.Min(count, bytesPerRead));
            BytesRead += read;

            return read;
        }
    }
}
