// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Text;
using CsvHelper;
using Headless.Checks;
using Headless.Tabular.Guards;

namespace Headless.Tabular.Csv;

/// <summary>
/// Guarded streaming CSV reader over <see cref="CsvReader" /> (CsvHelper v34): enforces byte, row, column, and
/// record-length limits, strict encoding, explicit parse culture, delimiter sniffing / <c>sep=</c>, and bad-row error
/// reporting with 1-based row numbers.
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
        var input = await TabularEncodingGuard
            .PrepareAsync(stream, options, limits.MaxBytes, cancellationToken)
            .ConfigureAwait(false);

        var errors = new List<TabularRowError>();
        var rowCounter = new RowCounter();
        var headerPending = options.HasHeaderRow;
        CsvReader? reader = null;

        try
        {
            var csvOptions = new CsvReaderOptions
            {
                FormatProvider = options.Culture,
                // The header is read as the first record, so the callbacks below also see the lines above it.
                HasHeader = false,
                TrimWhitespace = options.TrimWhitespace,
                MaxRecordSize = limits.MaxRecordLength,
                TrackLineNumbers = true,
                // The parser drops empty lines without a trace, so they are skipped here, where they can be counted.
                SkipEmptyLines = false,
                ShouldSkipRecord = record =>
                {
                    if (!_IsBlankLine(record.RawRecord, options))
                    {
                        return false;
                    }

                    if (!headerPending)
                    {
                        rowCounter.SkipBlankLine();
                    }

                    return true;
                },
                Separator = string.IsNullOrEmpty(options.Delimiter) ? null : options.Delimiter[0],
                MalformedData = CsvMalformedDataHandling.Skip,
                OnMalformedRecord = malformed =>
                {
                    if (headerPending)
                    {
                        // Skipping it would turn the first data row into the header.
                        throw new TabularException(TabularErrors.TabularMalformedRecord(1), rowNumber: 1);
                    }

                    // The parser's record number does not count skipped records, so the next good row would repeat it.
                    var rowNumber = rowCounter.Next();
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
                            Message = TabularErrors.TabularMalformedRecord(rowNumber).Description,
                            RawValue = options.IncludeCellValues ? malformed.RawRecord : null,
                        }
                    );
                },
            };

            reader = input.Stream is not null
                ? CsvReader.Create(input.Stream, csvOptions, leaveOpen: true)
                : CsvReader.Create(input.TextReader!, csvOptions, leaveOpen: true);

            bool hasFirst;
            try
            {
                hasFirst = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DecoderFallbackException ex)
            {
                throw new TabularException(TabularErrors.TabularInvalidEncoding(), ex);
            }
            catch (Exception ex) when (_IsRecordTooLarge(ex))
            {
                throw new TabularException(
                    TabularErrors.TabularRecordLengthExceeded(1, limits.MaxRecordLength),
                    ex,
                    rowNumber: 1
                );
            }

            var count = hasFirst ? reader.FieldCount : 0;
            if (count > limits.MaxColumns)
            {
                throw new TabularException(TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns));
            }

            var headers = new string[count];
            string?[]? firstRow = null;
            var firstRowNumber = 0;

            if (options.HasHeaderRow)
            {
                for (var i = 0; i < count; i++)
                {
                    headers[i] = _ReadCell(reader, i, options.TrimWhitespace) ?? "";
                }

                headerPending = false;
            }
            else if (hasFirst)
            {
                firstRowNumber = rowCounter.Next();
                firstRow = new string?[count];
                for (var i = 0; i < count; i++)
                {
                    headers[i] = $"Column{(i + 1).ToString(CultureInfo.InvariantCulture)}";
                    firstRow[i] = _ReadCell(reader, i, options.TrimWhitespace);
                }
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

            bool hasNext;
            try
            {
                hasNext = await _reader.ReadAsync(cancellationToken).ConfigureAwait(false);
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
                var oversizedRowNumber = _rowCounter.Next();
                throw new TabularException(
                    TabularErrors.TabularRecordLengthExceeded(oversizedRowNumber, _limits.MaxRecordLength),
                    ex,
                    rowNumber: oversizedRowNumber
                );
            }

            if (!hasNext)
            {
                yield break;
            }

            var dataRowNumber = _rowCounter.Next();
            if (_rowCounter.RecordCount > _limits.MaxRows)
            {
                throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
            }

            var fieldCount = _reader.FieldCount;
            if (fieldCount > _limits.MaxColumns)
            {
                throw new TabularException(
                    TabularErrors.TabularColumnLimitExceeded(_limits.MaxColumns),
                    rowNumber: dataRowNumber
                );
            }

            var targetWidth = Math.Max(_headers.Length, fieldCount);
            var values = new string?[targetWidth];
            var totalChars = 0;

            for (var i = 0; i < fieldCount; i++)
            {
                var cell = _ReadCell(_reader, i, _options.TrimWhitespace);
                values[i] = cell;
                if (cell is not null)
                {
                    totalChars += cell.Length;
                    if (totalChars > _limits.MaxRecordLength)
                    {
                        throw new TabularException(
                            TabularErrors.TabularRecordLengthExceeded(dataRowNumber, _limits.MaxRecordLength),
                            rowNumber: dataRowNumber
                        );
                    }
                }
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

    // A line of only tabs is a record of empty cells in a tab-separated file.
    private static bool _IsBlankLine(ReadOnlySpan<byte> line, TabularReadOptions options)
    {
        var separator = string.IsNullOrEmpty(options.Delimiter) ? '\t' : options.Delimiter[0];

        return line.IsEmpty
            || (options.TrimWhitespace && !line.ContainsAnyExcept(" \t\v\f\r"u8) && !line.Contains((byte)separator));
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

    /// <summary>
    /// Numbers good records, malformed records, and blank lines in one sequence, so a row number names the row a
    /// spreadsheet shows and no two records share one.
    /// </summary>
    private sealed class RowCounter
    {
        private int _last;

        /// <summary>Gets the number of records so far, without blank lines, which do not count toward the row limit.</summary>
        public int RecordCount { get; private set; }

        public int Next()
        {
            RecordCount++;
            return ++_last;
        }

        public void SkipBlankLine() => _last++;
    }

    private static bool _IsRecordTooLarge(Exception ex)
    {
        return ex.Message.Contains("MaxRecordSize", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("maximum record", StringComparison.OrdinalIgnoreCase)
            || ex.GetType().Name.Contains("RecordTooLarge", StringComparison.OrdinalIgnoreCase);
    }
}
