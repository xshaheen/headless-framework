// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Tabular.Guards;
using Sylvan.Data.Excel;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// Guarded forward-only <c>.xlsx</c> reader wrapping <see cref="ExcelDataReader" /> (Sylvan.Data.Excel) behind
/// <see cref="TabularZipGuard" />. Rejects legacy <c>.xls</c>, enforces zip budgets before parsing, and applies
/// explicit parse culture plus row, column, and record-length limits.
/// </summary>
internal sealed class XlsxTabularReader : ITabularRowReader
{
    private readonly ExcelDataReader _reader;
    private readonly TabularLimitsOptions _limits;
    private readonly TabularReadOptions _options;
    private readonly List<TabularRowError> _errors = [];
    private readonly string[] _headers;
    private readonly Dictionary<string, int> _headerIndex;
    private bool _disposed;

    private XlsxTabularReader(
        ExcelDataReader reader,
        TabularLimitsOptions limits,
        TabularReadOptions options,
        string[] headers,
        Dictionary<string, int> headerIndex
    )
    {
        _reader = reader;
        _limits = limits;
        _options = options;
        _headers = headers;
        _headerIndex = headerIndex;
    }

    public TabularFormat Format => TabularFormat.Xlsx;

    public IReadOnlyList<string> Headers => _headers;

    public IReadOnlyList<TabularRowError> Errors => _errors;

    public static async ValueTask<XlsxTabularReader> OpenAsync(
        Stream stream,
        TabularReadOptions options,
        TabularLimitsOptions limits,
        CancellationToken cancellationToken
    )
    {
        var (seekable, ownsStream) = await TabularZipGuard
            .ValidateAndPrepareAsync(stream, limits, cancellationToken)
            .ConfigureAwait(false);

        ExcelDataReader? reader = null;
        try
        {
            var excelOptions = new ExcelDataReaderOptions
            {
                Culture = options.Culture,
                OwnsStream = ownsStream,
                Schema = options.HasHeaderRow ? ExcelSchema.Dynamic : ExcelSchema.NoHeaders,
            };

            reader = await ExcelDataReader
                .CreateAsync(seekable, ExcelWorkbookType.ExcelXml, excelOptions, cancellationToken)
                .ConfigureAwait(false);

            if (!string.IsNullOrEmpty(options.SheetName))
            {
                if (!reader.TryOpenWorksheet(options.SheetName))
                {
                    throw new TabularException(TabularErrors.TabularSheetNotFound(options.SheetName));
                }
            }
            else if (options.SheetIndex > 0)
            {
                var names = reader.WorksheetNames.ToArray();
                if (options.SheetIndex >= names.Length || !reader.TryOpenWorksheet(names[options.SheetIndex]))
                {
                    throw new TabularException(
                        TabularErrors.TabularSheetNotFound(options.SheetIndex.ToString(CultureInfo.InvariantCulture))
                    );
                }
            }

            var fieldCount = reader.FieldCount;
            if (fieldCount > limits.MaxColumns)
            {
                throw new TabularException(TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns));
            }

            var headers = new string[fieldCount];
            for (var i = 0; i < fieldCount; i++)
            {
                if (options.HasHeaderRow)
                {
                    var name = reader.GetName(i) ?? string.Empty;
                    headers[i] = options.TrimWhitespace ? name.Trim() : name;
                }
                else
                {
                    headers[i] = $"Column{(i + 1).ToString(CultureInfo.InvariantCulture)}";
                }
            }

            var headerIndex = _BuildHeaderIndex(headers);
            return new XlsxTabularReader(reader, limits, options, headers, headerIndex);
        }
        catch (TabularException)
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
            else if (ownsStream)
            {
                await seekable.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException)
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
            else if (ownsStream)
            {
                await seekable.DisposeAsync().ConfigureAwait(false);
            }

            throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
        }
    }

    public async IAsyncEnumerable<TabularRow> ReadRowsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);

        var dataRowNumber = 0;

        while (await _reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            dataRowNumber++;
            if (dataRowNumber > _limits.MaxRows)
            {
                throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
            }

            var rowFieldCount = Math.Max(_headers.Length, _reader.RowFieldCount);
            if (rowFieldCount > _limits.MaxColumns)
            {
                throw new TabularException(
                    TabularErrors.TabularColumnLimitExceeded(_limits.MaxColumns),
                    rowNumber: dataRowNumber
                );
            }

            var values = new string?[rowFieldCount];
            var totalChars = 0;

            for (var i = 0; i < rowFieldCount; i++)
            {
                string? text;
                if (
                    i >= _reader.RowFieldCount
                    || await _reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                )
                {
                    text = null;
                }
                else
                {
                    text = _ReadCellText(_reader, i, _options.Culture);
                    if (text is not null && _options.TrimWhitespace)
                    {
                        text = text.Trim();
                    }
                }

                values[i] = text;

                if (text is not null)
                {
                    totalChars += text.Length;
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
    }

    private static string? _ReadCellText(ExcelDataReader reader, int ordinal, CultureInfo culture)
    {
        var dataType = reader.GetExcelDataType(ordinal);
        return dataType switch
        {
            ExcelDataType.Null => null,
            ExcelDataType.String => reader.GetString(ordinal),
            ExcelDataType.Boolean => reader.GetBoolean(ordinal) ? "true" : "false",
            ExcelDataType.DateTime => reader.GetDateTime(ordinal).ToString("O", culture),
            ExcelDataType.Numeric => reader.GetDouble(ordinal).ToString("G17", culture),
            ExcelDataType.Error => reader.GetFormulaError(ordinal).ToString(),
            _ => reader.GetString(ordinal),
        };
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
}
