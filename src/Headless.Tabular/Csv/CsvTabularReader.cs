// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Text;
using CsvHelper;
using Headless.Checks;
using Headless.Tabular.Guards;

namespace Headless.Tabular.Csv;

/// <summary>
/// Guarded streaming CSV reader over <see cref="CsvReader" /> (CsvHelper v34): enforces byte, row, column, and
/// record-length limits, strict encoding, explicit parse culture, delimiter sniffing / <c>sep=</c>, strict or lenient
/// quote handling, and bad-row error reporting with 1-based physical file row numbers matching <c>.xlsx</c>.
/// </summary>
internal sealed class CsvTabularReader : ITabularRowReader
{
    private readonly PreparedCsvInput _input;
    private readonly CsvReader _reader;
    private readonly TabularLimitsOptions _limits;
    private readonly TabularReadOptions _options;
    private readonly List<TabularRowError> _errors;
    private readonly string[] _headers;
    private readonly Dictionary<string, int> _headerIndex;
    private readonly RowCounter _rowCounter;
    private readonly int _preReadFirstDataRowNumber;
    private readonly bool _hasPreReadFirstDataRow;
    private string?[]? _preReadFirstDataRow;
    private bool _disposed;

    private CsvTabularReader(
        PreparedCsvInput input,
        CsvReader reader,
        TabularLimitsOptions limits,
        TabularReadOptions options,
        List<TabularRowError> errors,
        RowCounter rowCounter,
        string[] headers,
        Dictionary<string, int> headerIndex,
        string?[]? preReadFirstDataRow,
        int preReadFirstDataRowNumber
    )
    {
        _input = input;
        _reader = reader;
        _limits = limits;
        _options = options;
        _errors = errors;
        _rowCounter = rowCounter;
        _headers = headers;
        _headerIndex = headerIndex;
        _preReadFirstDataRow = preReadFirstDataRow;
        _preReadFirstDataRowNumber = preReadFirstDataRowNumber;
        _hasPreReadFirstDataRow = preReadFirstDataRow is not null;
    }

    public TabularFormat Format => TabularFormat.Csv;

    public IReadOnlyList<string> Headers => _headers;

    public IReadOnlyList<TabularRowError> Errors => _errors;

    public static async ValueTask<CsvTabularReader> OpenAsync(
        Stream stream,
        TabularReadOptions options,
        TabularLimitsOptions limits,
        CancellationToken cancellationToken
    )
    {
        Argument.IsInEnum(options.QuoteMode, paramName: nameof(TabularReadOptions.QuoteMode));

        var headerRowIndex = options.HeaderRowIndex;
        if (options.HasHeaderRow && headerRowIndex < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HeaderRowIndex must be at least 1.");
        }

        var startRow = options.StartRow ?? (options.HasHeaderRow ? headerRowIndex + 1 : 1);
        if (startRow < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartRow must be at least 1.");
        }

        if (options.HasHeaderRow && startRow <= headerRowIndex)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "StartRow must be greater than HeaderRowIndex.");
        }

        var separator = CsvDelimiter.ParseOptional(options.Delimiter, nameof(options.Delimiter));

        var input = await TabularEncodingGuard
            .PrepareAsync(stream, options, limits.MaxBytes, cancellationToken)
            .ConfigureAwait(false);

        var errors = new List<TabularRowError>();
        var rowCounter = new RowCounter(options.HasHeaderRow);
        CsvReader? reader = null;

        try
        {
            var csvOptions = new CsvReaderOptions
            {
                FormatProvider = options.Culture,
                // The header is read as the first non-skipped record, so the callbacks below also see rows above it.
                HasHeader = false,
                TrimWhitespace = options.TrimWhitespace,
                MaxRecordSize = limits.MaxRecordLength,
                TrackLineNumbers = true,
                // The parser drops empty lines without a trace, so they are handled here, where they can be counted or yielded.
                SkipEmptyLines = false,
                ShouldSkipRecord = record =>
                {
                    if (rowCounter.TakeSkipMalformedRecord())
                    {
                        return true;
                    }

                    var nextFileRow = rowCounter.FileRow + 1;
                    var isBlank = _IsBlankLine(record.RawRecord, options, separator);

                    if (rowCounter.HeaderPending)
                    {
                        if (nextFileRow < headerRowIndex || isBlank)
                        {
                            rowCounter.SkipBeforeHeader();
                            return true;
                        }

                        return false;
                    }

                    if (nextFileRow < startRow)
                    {
                        rowCounter.SkipDataRow();
                        return true;
                    }

                    if (isBlank)
                    {
                        if (options.SkipEmptyRows)
                        {
                            rowCounter.SkipDataRow();
                            return true;
                        }

                        rowCounter.LastRecordWasBlank = true;
                        return false;
                    }

                    return false;
                },
                Separator = separator,
                MalformedData =
                    options.QuoteMode == TabularQuoteMode.Lenient
                        ? CsvMalformedDataHandling.Recover
                        : CsvMalformedDataHandling.Skip,
                OnMalformedRecord = malformed =>
                {
                    if (
                        options.QuoteMode == TabularQuoteMode.Lenient
                        && malformed.Reason == CsvMalformedReason.StrayQuote
                        && _HasOnlyStrayQuotes(malformed.RawRecord, reader!.Separator, options.TrimWhitespace)
                    )
                    {
                        return;
                    }

                    var nextFileRow = rowCounter.FileRow + 1;

                    if (rowCounter.HeaderPending)
                    {
                        if (nextFileRow < headerRowIndex)
                        {
                            rowCounter.SkipBeforeHeader();
                            if (!malformed.Skipped)
                            {
                                rowCounter.MarkSkipMalformedRecord();
                            }

                            return;
                        }

                        // Skipping a malformed header would turn the first data row into the header.
                        var headerFileRow = rowCounter.SkipBeforeHeader();
                        throw new TabularException(
                            TabularErrors.TabularMalformedRecord(headerFileRow),
                            rowNumber: headerFileRow
                        );
                    }

                    if (nextFileRow < startRow)
                    {
                        rowCounter.SkipDataRow();
                        if (!malformed.Skipped)
                        {
                            rowCounter.MarkSkipMalformedRecord();
                        }

                        return;
                    }

                    // The parser's record number does not count skipped records, so the next good row would repeat it.
                    var rowNumber = rowCounter.NextDataRow();
                    if (rowCounter.RecordCount > limits.MaxRows)
                    {
                        // Checked here because the parser returns only at the next good record, which may never come.
                        throw new TabularException(TabularErrors.TabularRowLimitExceeded(limits.MaxRows));
                    }

                    errors.Add(
                        new TabularRowError
                        {
                            RowNumber = rowNumber,
                            Column = null,
                            Code = TabularErrors.Codes.TabularMalformedRecord,
                            Message = TabularErrors.TabularMalformedRecord(rowNumber).Message,
                            RawValue = options.IncludeCellValues ? malformed.RawRecord : null,
                        }
                    );

                    if (!malformed.Skipped)
                    {
                        rowCounter.MarkSkipMalformedRecord();
                    }
                },
            };

            reader = input.Stream is not null
                ? CsvReader.Create(input.Stream, csvOptions, leaveOpen: true)
                : CsvReader.Create(input.TextReader!, csvOptions, leaveOpen: true);

            var hasFirst = await _ReadNextRecordAsync(reader, rowCounter, limits, cancellationToken)
                .ConfigureAwait(false);

            string[] headers;
            string?[]? firstRow = null;
            var firstRowNumber = 0;

            if (options.HasHeaderRow)
            {
                if (hasFirst)
                {
                    rowCounter.ConsumeHeader();
                    var count = reader.FieldCount;
                    if (count > limits.MaxColumns)
                    {
                        throw new TabularException(TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns));
                    }

                    headers = new string[count];
                    for (var i = 0; i < count; i++)
                    {
                        headers[i] = _ReadCell(reader, i, options.TrimWhitespace) ?? "";
                    }
                }
                else
                {
                    headers = [];
                }
            }
            else if (hasFirst)
            {
                headers = [];
                while (hasFirst)
                {
                    var isBlank = rowCounter.TakeLastRecordWasBlank();
                    if (isBlank)
                    {
                        firstRowNumber = rowCounter.NextDataRow();
                        headers = [];
                        firstRow = [];
                        break;
                    }

                    var candidateRowNumber = rowCounter.FileRow + 1;
                    var count = reader.FieldCount;
                    if (count > limits.MaxColumns)
                    {
                        throw new TabularException(
                            TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns),
                            rowNumber: candidateRowNumber
                        );
                    }

                    var candidateRow = new string?[count];
                    var totalChars = 0;
                    var allEmpty = true;
                    for (var i = 0; i < count; i++)
                    {
                        var cell = _ReadCell(reader, i, options.TrimWhitespace);
                        candidateRow[i] = cell;
                        if (!string.IsNullOrEmpty(cell))
                        {
                            allEmpty = false;
                            totalChars += cell.Length;
                            if (totalChars > limits.MaxRecordLength)
                            {
                                throw new TabularException(
                                    TabularErrors.TabularRecordLengthExceeded(
                                        candidateRowNumber,
                                        limits.MaxRecordLength
                                    ),
                                    rowNumber: candidateRowNumber
                                );
                            }
                        }
                    }

                    if (allEmpty && options.SkipEmptyRows)
                    {
                        rowCounter.SkipDataRow();
                        hasFirst = await _ReadNextRecordAsync(reader, rowCounter, limits, cancellationToken)
                            .ConfigureAwait(false);
                        continue;
                    }

                    firstRowNumber = rowCounter.NextDataRow();
                    headers = new string[count];
                    for (var i = 0; i < count; i++)
                    {
                        headers[i] = $"Column{(i + 1).ToString(CultureInfo.InvariantCulture)}";
                    }

                    firstRow = candidateRow;
                    break;
                }
            }
            else
            {
                headers = [];
            }

            var headerIndex = _BuildHeaderIndex(headers);
            return new CsvTabularReader(
                input,
                reader,
                limits,
                options,
                errors,
                rowCounter,
                headers,
                headerIndex,
                firstRow,
                firstRowNumber
            );
        }
        catch
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }

            await input.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async IAsyncEnumerable<TabularRow> ReadRowsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);

        if (_hasPreReadFirstDataRow && _preReadFirstDataRow is { } preRead)
        {
            _preReadFirstDataRow = null;
            if (_rowCounter.RecordCount > _limits.MaxRows)
            {
                throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
            }

            yield return new TabularRow(_preReadFirstDataRowNumber, _headers, preRead, _headerIndex);
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var hasNext = await _ReadNextRecordAsync(_reader, _rowCounter, _limits, cancellationToken)
                .ConfigureAwait(false);

            if (!hasNext)
            {
                yield break;
            }

            var isBlank = _rowCounter.TakeLastRecordWasBlank();
            if (isBlank)
            {
                var blankRowNumber = _rowCounter.NextDataRow();
                if (_rowCounter.RecordCount > _limits.MaxRows)
                {
                    throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
                }

                yield return new TabularRow(blankRowNumber, _headers, new string?[_headers.Length], _headerIndex);
                continue;
            }

            var candidateRowNumber = _rowCounter.FileRow + 1;
            var fieldCount = _reader.FieldCount;
            if (fieldCount > _limits.MaxColumns)
            {
                throw new TabularException(
                    TabularErrors.TabularColumnLimitExceeded(_limits.MaxColumns),
                    rowNumber: candidateRowNumber
                );
            }

            var targetWidth = Math.Max(_headers.Length, fieldCount);
            var values = new string?[targetWidth];
            var totalChars = 0;
            var allEmpty = true;

            for (var i = 0; i < fieldCount; i++)
            {
                var cell = _ReadCell(_reader, i, _options.TrimWhitespace);
                values[i] = cell;
                if (!string.IsNullOrEmpty(cell))
                {
                    allEmpty = false;
                    totalChars += cell.Length;
                    if (totalChars > _limits.MaxRecordLength)
                    {
                        throw new TabularException(
                            TabularErrors.TabularRecordLengthExceeded(candidateRowNumber, _limits.MaxRecordLength),
                            rowNumber: candidateRowNumber
                        );
                    }
                }
            }

            // Skip separator-only padding rows (e.g. ",,,,") whose parsed fields are all empty, matching .xlsx.
            if (allEmpty && _options.SkipEmptyRows)
            {
                _rowCounter.SkipDataRow();
                continue;
            }

            var dataRowNumber = _rowCounter.NextDataRow();
            if (_rowCounter.RecordCount > _limits.MaxRows)
            {
                throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
            }

            yield return new TabularRow(dataRowNumber, _headers, values, _headerIndex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _reader.DisposeAsync().ConfigureAwait(false);
        await _input.DisposeAsync().ConfigureAwait(false);
    }

    private static async ValueTask<bool> _ReadNextRecordAsync(
        CsvReader reader,
        RowCounter rowCounter,
        TabularLimitsOptions limits,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (TabularException)
        {
            throw;
        }
        catch (DecoderFallbackException ex)
        {
            throw new TabularException(TabularErrors.TabularInvalidEncoding(), ex);
        }
        catch (Exception ex) when (_IsRecordTooLarge(ex))
        {
            var oversizedRowNumber = rowCounter.FileRow + 1;
            throw new TabularException(
                TabularErrors.TabularRecordLengthExceeded(oversizedRowNumber, limits.MaxRecordLength),
                ex,
                rowNumber: oversizedRowNumber
            );
        }
    }

    // A line of only tabs is a record of empty cells in a tab-separated file (evaluated as empty data row later).
    private static bool _IsBlankLine(ReadOnlySpan<byte> line, TabularReadOptions options, char? separator)
    {
        var effectiveSeparator = separator ?? '\t';

        return line.IsEmpty
            || (
                options.TrimWhitespace
                && !line.ContainsAnyExcept(" \t\v\f\r"u8)
                && (effectiveSeparator > 0x7F || !line.Contains((byte)effectiveSeparator))
            );
    }

    private static string? _ReadCell(CsvReader reader, int index, bool trim)
    {
        var value = reader.GetString(index);
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return trim ? value.Trim() : value;
    }

    private static Dictionary<string, int> _BuildHeaderIndex(string[] headers)
    {
        var map = new Dictionary<string, int>(headers.Length, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < headers.Length; i++)
        {
            if (!string.IsNullOrEmpty(headers[i]))
            {
                map.TryAdd(headers[i], i);
            }
        }

        return map;
    }

    // CsvHelper reports only the first malformed reason per record, so confirm a StrayQuote record does not also carry
    // text after a closing quote or an unterminated quoted field later in the same record.
    private static bool _HasOnlyStrayQuotes(ReadOnlySpan<char> rawRecord, char separator, bool trimWhitespace)
    {
        const int startOfField = 0;
        const int inUnquotedField = 1;
        const int inQuotedField = 2;
        const int afterClosingQuote = 3;
        const int trailingWhitespaceAfterQuote = 4;

        var state = startOfField;

        for (var i = 0; i < rawRecord.Length; i++)
        {
            var c = rawRecord[i];
            switch (state)
            {
                case startOfField:
                    if (c == separator)
                    {
                        break;
                    }

                    if (c == '"')
                    {
                        state = inQuotedField;
                    }
                    else if (!trimWhitespace || c is not (' ' or '\t'))
                    {
                        state = inUnquotedField;
                    }

                    break;

                case inUnquotedField:
                    if (c == separator)
                    {
                        state = startOfField;
                    }

                    break;

                case inQuotedField:
                    if (c == '"')
                    {
                        state = afterClosingQuote;
                    }

                    break;

                case afterClosingQuote:
                    if (c == '"')
                    {
                        state = inQuotedField;
                    }
                    else if (c == separator)
                    {
                        state = startOfField;
                    }
                    else if (trimWhitespace && c is ' ' or '\t')
                    {
                        state = trailingWhitespaceAfterQuote;
                    }
                    else
                    {
                        return false;
                    }

                    break;

                case trailingWhitespaceAfterQuote:
                    if (c == separator)
                    {
                        state = startOfField;
                    }
                    else if (c is not (' ' or '\t'))
                    {
                        return false;
                    }

                    break;
            }
        }

        return state != inQuotedField;
    }

    /// <summary>
    /// Tracks the 1-based physical file row number across headers, blank lines, skipped records, and malformed records
    /// in one sequence so CSV row numbers align with <c>.xlsx</c> worksheet row numbers.
    /// </summary>
    private sealed class RowCounter(bool headerPending)
    {
        private bool _skipMalformedRecord;

        public bool HeaderPending { get; private set; } = headerPending;

        public int FileRow { get; private set; }

        public bool LastRecordWasBlank { get; set; }

        /// <summary>Gets the number of data records so far that count toward <see cref="TabularLimitsOptions.MaxRows" />.</summary>
        public int RecordCount { get; private set; }

        public int SkipBeforeHeader() => ++FileRow;

        public void ConsumeHeader()
        {
            FileRow++;
            HeaderPending = false;
        }

        public int NextDataRow()
        {
            RecordCount++;
            return ++FileRow;
        }

        public void SkipDataRow() => FileRow++;

        public bool TakeLastRecordWasBlank()
        {
            var wasBlank = LastRecordWasBlank;
            LastRecordWasBlank = false;
            return wasBlank;
        }

        public void MarkSkipMalformedRecord() => _skipMalformedRecord = true;

        public bool TakeSkipMalformedRecord()
        {
            if (!_skipMalformedRecord)
            {
                return false;
            }

            _skipMalformedRecord = false;
            return true;
        }
    }

    private static bool _IsRecordTooLarge(Exception ex)
    {
        return ex.Message.Contains("MaxRecordSize", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("maximum record", StringComparison.OrdinalIgnoreCase)
            || ex.GetType().Name.Contains("RecordTooLarge", StringComparison.OrdinalIgnoreCase);
    }
}
