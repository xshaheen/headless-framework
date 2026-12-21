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
    private readonly bool _hasPreReadFirstDataRow;
    private string?[]? _preReadFirstDataRow;
    private bool _disposed;

    private CsvTabularReader(
        PreparedCsvInput input,
        CsvReader reader,
        TabularLimitsOptions limits,
        TabularReadOptions options,
        List<TabularRowError> errors,
        string[] headers,
        Dictionary<string, int> headerIndex,
        string?[]? preReadFirstDataRow
    )
    {
        _input = input;
        _reader = reader;
        _limits = limits;
        _options = options;
        _errors = errors;
        _headers = headers;
        _headerIndex = headerIndex;
        _preReadFirstDataRow = preReadFirstDataRow;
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
        CsvReader? reader = null;

        try
        {
            var csvOptions = new CsvReaderOptions
            {
                FormatProvider = options.Culture,
                HasHeader = options.HasHeaderRow,
                TrimWhitespace = options.TrimWhitespace,
                MaxRecordSize = limits.MaxRecordLength,
                TrackLineNumbers = true,
                SkipEmptyLines = true,
                Separator = string.IsNullOrEmpty(options.Delimiter) ? null : options.Delimiter[0],
                MalformedData = CsvMalformedDataHandling.Skip,
                OnMalformedRecord = malformed =>
                {
                    var rowNumber = (int)Math.Max(1, malformed.RecordNumber);
                    errors.Add(
                        new TabularRowError
                        {
                            RowNumber = rowNumber,
                            Column = null,
                            Code = TabularErrors.Codes.TabularMalformedRecord,
                            Message = TabularErrors.TabularMalformedRecord(rowNumber).Description,
                            RawValue = malformed.RawRecord,
                        }
                    );
                },
            };

            reader = input.Stream is not null
                ? CsvReader.Create(input.Stream, csvOptions, leaveOpen: true)
                : CsvReader.Create(input.TextReader!, csvOptions, leaveOpen: true);

            string[] headers;
            string?[]? firstRow = null;

            if (options.HasHeaderRow)
            {
                try
                {
                    await reader.ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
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

                var rawHeaders = reader.Headers;
                if (rawHeaders.Count > limits.MaxColumns)
                {
                    throw new TabularException(TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns));
                }

                headers = new string[rawHeaders.Count];
                for (var i = 0; i < rawHeaders.Count; i++)
                {
                    headers[i] = options.TrimWhitespace ? rawHeaders[i].Trim() : rawHeaders[i];
                }
            }
            else
            {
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

                if (hasFirst)
                {
                    var count = reader.FieldCount;
                    if (count > limits.MaxColumns)
                    {
                        throw new TabularException(TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns));
                    }

                    headers = new string[count];
                    firstRow = new string?[count];
                    for (var i = 0; i < count; i++)
                    {
                        headers[i] = $"Column{(i + 1).ToString(CultureInfo.InvariantCulture)}";
                        firstRow[i] = _ReadCell(reader, i, options.TrimWhitespace);
                    }
                }
                else
                {
                    headers = [];
                }
            }

            var headerIndex = _BuildHeaderIndex(headers);
            return new CsvTabularReader(input, reader, limits, options, errors, headers, headerIndex, firstRow);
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

        var dataRowNumber = 0;

        if (_hasPreReadFirstDataRow && _preReadFirstDataRow is { } preRead)
        {
            _preReadFirstDataRow = null;
            dataRowNumber = 1;
            if (dataRowNumber > _limits.MaxRows)
            {
                throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
            }

            yield return new TabularRow(dataRowNumber, _headers, preRead, _headerIndex);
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
                throw new TabularException(
                    TabularErrors.TabularRecordLengthExceeded(dataRowNumber + 1, _limits.MaxRecordLength),
                    ex,
                    rowNumber: dataRowNumber + 1
                );
            }

            if (!hasNext)
            {
                yield break;
            }

            dataRowNumber++;
            if (dataRowNumber > _limits.MaxRows)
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

    private static bool _IsRecordTooLarge(Exception ex)
    {
        return ex.Message.Contains("MaxRecordSize", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("maximum record", StringComparison.OrdinalIgnoreCase)
            || ex.GetType().Name.Contains("RecordTooLarge", StringComparison.OrdinalIgnoreCase);
    }
}
