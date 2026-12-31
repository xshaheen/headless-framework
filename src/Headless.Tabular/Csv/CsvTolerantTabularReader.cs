// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Text;
using CsvHelper;
using Headless.Checks;
using Headless.Tabular.Guards;

namespace Headless.Tabular.Csv;

/// <summary>
/// CSV reader for <see cref="TabularQuoteMode.Tolerant" />. It applies the same limits, encoding rules, delimiter
/// detection, and row numbers as <see cref="CsvTabularReader" />, but no record is malformed, so each one can be
/// returned with its source text.
/// </summary>
internal sealed class CsvTolerantTabularReader : ITabularRowReader
{
    // What the delimiter detection of CsvHelper looks at before it decides.
    private const int _DetectionChars = 16_384;
    private const int _DetectionLines = 32;

    private readonly PreparedCsvInput _input;
    private readonly TextReader _text;
    private readonly CsvTolerantParser _parser;
    private readonly TabularReadOptions _options;
    private readonly TabularLimitsOptions _limits;
    private readonly int _startRow;

    // Text of the lines that no returned record carries yet.
    private readonly StringBuilder _skippedText;
    private string[] _headers = [];
    private Dictionary<string, int> _headerIndex = [];
    private TabularRow? _firstRow;
    private int _rowCount;
    private bool _disposed;

    private CsvTolerantTabularReader(
        PreparedCsvInput input,
        TextReader text,
        CsvTolerantParser parser,
        char delimiter,
        string directiveLine,
        TabularReadOptions options,
        TabularLimitsOptions limits,
        int startRow
    )
    {
        _input = input;
        _text = text;
        _parser = parser;
        _options = options;
        _limits = limits;
        _startRow = startRow;
        _skippedText = new StringBuilder(options.IncludeRawRecords ? directiveLine : null);
        CsvSource = new TabularCsvSource
        {
            Encoding = input.Encoding,
            HasByteOrderMark = input.HasByteOrderMark,
            Delimiter = delimiter,
        };
    }

    public TabularFormat Format => TabularFormat.Csv;

    public IReadOnlyList<string> Headers => _headers;

    public IReadOnlyList<TabularRowError> Errors => [];

    public TabularCsvSource CsvSource { get; private set; }

    public static async ValueTask<CsvTolerantTabularReader> OpenAsync(
        Stream stream,
        TabularReadOptions options,
        TabularLimitsOptions limits,
        CancellationToken cancellationToken
    )
    {
        var startRow = TabularHeaders.ResolveStartRow(options);
        var requestedDelimiter = CsvDelimiter.ParseOptional(options.Delimiter, nameof(options.Delimiter));

        var input = await TabularEncodingGuard
            .PrepareAsync(stream, options, limits.MaxBytes, cancellationToken)
            .ConfigureAwait(false);
        TextReader? text = null;
        CsvTolerantParser? parser = null;

        try
        {
#pragma warning disable CA2000 // False positive: the returned reader owns the text reader, and the catch block disposes it on failure.
            text = input.TextReader
                ?? new StreamReader(
                    input.Stream!,
                    // No preamble: the guard already removed the byte order mark, and a second one is data.
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: _DetectionChars,
                    leaveOpen: true
                );
#pragma warning restore CA2000

            var prefix = await _ReadPrefixAsync(text, cancellationToken).ConfigureAwait(false);
            var directiveLength = _FindDirective(prefix, requestedDelimiter, out var directiveDelimiter);
            var body = prefix[directiveLength..];
            var delimiter = requestedDelimiter ?? directiveDelimiter ?? _DetectDelimiter(body);

            parser = new CsvTolerantParser(text, body, delimiter, limits.MaxRecordLength, options.IncludeRawRecords);
            var reader = new CsvTolerantTabularReader(
                input,
                text,
                parser,
                delimiter,
                prefix[..directiveLength],
                options,
                limits,
                startRow
            );
            await reader._ReadHeadersAsync(cancellationToken).ConfigureAwait(false);

            return reader;
        }
        catch (Exception ex)
        {
            parser?.Dispose();
            text?.Dispose();
            await input.DisposeAsync().ConfigureAwait(false);

            if (ex is DecoderFallbackException)
            {
                throw new TabularException(TabularErrors.TabularInvalidEncoding(), ex);
            }

            throw;
        }
    }

    public async IAsyncEnumerable<TabularRow> ReadRowsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);

        if (_firstRow is { } first)
        {
            _firstRow = null;
            yield return first;
        }

        while (await _ReadRowAsync(cancellationToken).ConfigureAwait(false) is { } row)
        {
            yield return row;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _parser.Dispose();
        _text.Dispose();
        await _input.DisposeAsync().ConfigureAwait(false);
    }

    private async ValueTask _ReadHeadersAsync(CancellationToken cancellationToken)
    {
        if (!_options.HasHeaderRow)
        {
            // The first row decides how many columns to name.
            _firstRow = await _ReadRowAsync(cancellationToken, namesColumns: true).ConfigureAwait(false);
            return;
        }

        while (await _ReadRecordAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_parser.RecordNumber < _options.HeaderRowIndex || _IsBlank())
            {
                _SkipRecord();
                continue;
            }

            _EnsureColumnLimit();
            _headers = _ReadValues(_parser.FieldCount, out _)!;
            _headerIndex = TabularHeaders.BuildIndex(_headers);
            CsvSource = _DescribeSource(_TakeRawRecord(), trailingText: null);
            return;
        }

        _CompleteSource();
    }

    private async ValueTask<TabularRow?> _ReadRowAsync(CancellationToken cancellationToken, bool namesColumns = false)
    {
        while (await _ReadRecordAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var isBlank = _IsBlank();
            if (_parser.RecordNumber < _startRow || (isBlank && _options.SkipEmptyRows))
            {
                _SkipRecord();
                continue;
            }

            var fieldCount = isBlank ? 0 : _parser.FieldCount;
            if (!isBlank)
            {
                _EnsureColumnLimit();
            }

            var values = _ReadValues(fieldCount, out var allEmpty);

            // A record of delimiters only, such as ",,,,", is empty too, as it is for an .xlsx row.
            if (allEmpty && _options.SkipEmptyRows)
            {
                _SkipRecord();
                continue;
            }

            if (++_rowCount > _limits.MaxRows)
            {
                throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
            }

            if (namesColumns)
            {
                _headers = TabularHeaders.Synthesize(fieldCount);
                _headerIndex = TabularHeaders.BuildIndex(_headers);
            }

            return new TabularRow(_parser.RecordNumber, _headers, values, _headerIndex)
            {
                FieldCount = fieldCount,
                RawRecord = _TakeRawRecord(),
            };
        }

        _CompleteSource();

        return null;
    }

    private async ValueTask<bool> _ReadRecordAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _parser.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DecoderFallbackException ex)
        {
            throw new TabularException(TabularErrors.TabularInvalidEncoding(), ex);
        }
    }

    // A line of only tabs is a record of empty cells in a tab-separated file, so the parser does not call it whitespace.
    private bool _IsBlank() => _parser.FieldCount == 0 || (_options.TrimWhitespace && _parser.IsWhitespace);

    private void _EnsureColumnLimit()
    {
        if (_parser.FieldCount > _limits.MaxColumns)
        {
            throw new TabularException(
                TabularErrors.TabularColumnLimitExceeded(_limits.MaxColumns),
                rowNumber: _parser.RecordNumber
            );
        }
    }

    private string?[] _ReadValues(int fieldCount, out bool allEmpty)
    {
        var values = new string?[Math.Max(_headers.Length, fieldCount)];
        allEmpty = true;
        for (var i = 0; i < fieldCount; i++)
        {
            var value = _parser.GetField(i);
            values[i] = _options.TrimWhitespace ? value.Trim() : value;
            allEmpty = allEmpty && values[i]!.Length == 0;
        }

        return values;
    }

    private void _SkipRecord() => _skippedText.Append(_parser.RawText);

    private TabularRawRecord? _TakeRawRecord()
    {
        if (!_options.IncludeRawRecords)
        {
            return null;
        }

        var recordStart = _skippedText.Length;
        var fieldEnds = _IsBlank() ? [] : _parser.FieldEnds.ToArray();
        for (var i = 0; i < fieldEnds.Length; i++)
        {
            fieldEnds[i] += recordStart;
        }

        var text = _skippedText.Append(_parser.RawText).ToString();
        _skippedText.Clear();

        return new TabularRawRecord
        {
            Text = text,
            RecordStart = recordStart,
            FieldEnds = fieldEnds,
        };
    }

    private void _CompleteSource()
    {
        if (_options.IncludeRawRecords && CsvSource.TrailingText is null)
        {
            CsvSource = _DescribeSource(CsvSource.HeaderRecord, _skippedText.ToString());
        }
    }

    private TabularCsvSource _DescribeSource(TabularRawRecord? headerRecord, string? trailingText) =>
        new()
        {
            Encoding = _input.Encoding,
            HasByteOrderMark = _input.HasByteOrderMark,
            Delimiter = CsvSource.Delimiter,
            HeaderRecord = headerRecord,
            TrailingText = trailingText,
        };

    private static async ValueTask<string> _ReadPrefixAsync(TextReader text, CancellationToken cancellationToken)
    {
        var buffer = new char[_DetectionChars];
        var length = 0;
        while (length < buffer.Length && buffer.AsSpan(0, length).Count('\n') < _DetectionLines)
        {
            var read = await text.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        return new string(buffer, 0, length);
    }

    // Excel writes "sep=;" as the first line to name the delimiter. It is not a record.
    private static int _FindDirective(string prefix, char? requestedDelimiter, out char? delimiter)
    {
        delimiter = null;
        if (
            prefix.Length < 5
            || !prefix.StartsWith("sep=", StringComparison.OrdinalIgnoreCase)
            || (prefix.Length > 5 && prefix[5] is not ('\r' or '\n'))
            || prefix[4] is '\r' or '\n' or '"' or > '\x7F'
            || (requestedDelimiter is { } requested && requested != prefix[4])
        )
        {
            return 0;
        }

        delimiter = prefix[4];

        return prefix.Length switch
        {
            5 => 5,
            > 6 when prefix[5] == '\r' && prefix[6] == '\n' => 7,
            _ => 6,
        };
    }

    // CsvHelper detects it, so every quote mode picks the same delimiter for the same file.
    private static char _DetectDelimiter(string text)
    {
        using var reader = CsvReader.Create(
            new StringReader(text),
            new CsvReaderOptions
            {
                HasHeader = false,
                DetectSeparatorHint = false,
                MalformedData = CsvMalformedDataHandling.Recover,
            }
        );
        reader.Read();

        return reader.Separator;
    }
}
