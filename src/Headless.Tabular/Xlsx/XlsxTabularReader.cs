// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Xml;
using Headless.Checks;
using Headless.Tabular.Guards;
using Microsoft.Extensions.Options;
using Sylvan.Data.Excel;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// Guarded forward-only <c>.xlsx</c> worksheet reader reporting actual 1-based Excel row numbers
/// (<see cref="ExcelDataReader.RowNumber" />) with <c>HeaderRowIndex</c>, <c>StartRow</c>, and <c>SkipEmptyRows</c>
/// support.
/// </summary>
internal sealed class XlsxTabularReader : ITabularRowReader
{
    private readonly XlsxTabularWorkbookSession _workbookSession;
    private readonly ExcelDataReader _reader;
    private readonly TabularLimitsOptions _limits;
    private readonly TabularReadOptions _options;
    private readonly List<TabularRowError> _errors;
    private readonly string[] _headers;
    private readonly Dictionary<string, int> _headerIndex;
    private readonly int _startRow;
    private readonly bool _ownsWorkbookSession;
    private readonly int _detailedErrorBudget;
    private TabularRow? _preReadFirstDataRow;
    private bool _disposed;

    internal XlsxTabularReader(
        XlsxTabularWorkbookSession workbookSession,
        ExcelDataReader reader,
        TabularLimitsOptions limits,
        TabularReadOptions options,
        string[] headers,
        Dictionary<string, int> headerIndex,
        int startRow,
        TabularRow? preReadFirstDataRow,
        List<TabularRowError> errors,
        bool ownsWorkbookSession,
        int detailedErrorBudget
    )
    {
        _detailedErrorBudget = detailedErrorBudget;
        _workbookSession = workbookSession;
        _reader = reader;
        _limits = limits;
        _options = options;
        _headers = headers;
        _headerIndex = headerIndex;
        _startRow = startRow;
        _preReadFirstDataRow = preReadFirstDataRow;
        _errors = errors;
        _ownsWorkbookSession = ownsWorkbookSession;
    }

    public TabularFormat Format => TabularFormat.Xlsx;

    public IReadOnlyList<string> Headers => _headers;

    public IReadOnlyList<TabularRowError> Errors => _errors;

    public static async ValueTask<ITabularRowReader> OpenAsync(
        Stream stream,
        TabularReadOptions options,
        TabularLimitsOptions limits,
        int detailedErrorBudget,
        CancellationToken cancellationToken
    )
    {
        var session = await XlsxTabularWorkbookSession
            .OpenAsync(stream, options, limits, detailedErrorBudget, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            return await session
                .OpenConfiguredSheetAndOwnSessionAsync(options, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async IAsyncEnumerable<TabularRow> ReadRowsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);

        var dataRowCount = 0;

        if (_preReadFirstDataRow is { } first)
        {
            _preReadFirstDataRow = null;
            dataRowCount++;
            if (dataRowCount > _limits.MaxRows)
            {
                throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
            }

            yield return first;
        }

        while (await XlsxTabularWorkbookSession.ReadNextRowAsync(_reader, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var excelRowNumber = _reader.RowNumber;
            if (excelRowNumber < _startRow)
            {
                continue;
            }

            var rowFieldCount = Math.Max(_headers.Length, _reader.RowFieldCount);
            if (rowFieldCount > _limits.MaxColumns)
            {
                throw new TabularException(
                    TabularErrors.TabularColumnLimitExceeded(_limits.MaxColumns),
                    rowNumber: excelRowNumber
                );
            }

            var (values, isEmpty, formulaErrors) = await XlsxTabularWorkbookSession
                .ReadRowValuesAsync(_reader, rowFieldCount, excelRowNumber, _limits, _options, cancellationToken)
                .ConfigureAwait(false);

            if (isEmpty && _options.SkipEmptyRows)
            {
                continue;
            }

            dataRowCount++;
            if (dataRowCount > _limits.MaxRows)
            {
                throw new TabularException(TabularErrors.TabularRowLimitExceeded(_limits.MaxRows));
            }

            // Listed before the row is yielded, so a consumer that reads Errors per row finds this row's cells.
            XlsxTabularWorkbookSession.AddFormulaErrors(
                _errors,
                excelRowNumber,
                _headers,
                formulaErrors,
                _options,
                _detailedErrorBudget
            );

            yield return new TabularRow(excelRowNumber, _headers, values, _headerIndex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsWorkbookSession)
        {
            await _workbookSession.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Multi-sheet <c>.xlsx</c> workbook reader wrapping <see cref="ExcelDataReader" /> (Sylvan.Data.Excel) behind
/// <see cref="TabularZipGuard" /> so callers can inspect worksheet names and read multiple sheets without re-opening
/// or re-buffering the archive.
/// </summary>
internal sealed class XlsxTabularWorkbookReader(IOptions<TabularOptions> options) : ITabularWorkbookReader
{
    public async ValueTask<ITabularWorkbookSession> OpenAsync(
        Stream stream,
        TabularReadOptions? readOptions = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(stream);
        TabularLimitsOptionsValidator.ValidateOrThrow(readOptions?.Limits, nameof(readOptions));

        var effectiveOptions = readOptions ?? new TabularReadOptions();
        var limits = effectiveOptions.Limits ?? options.Value.Limits;

        return await XlsxTabularWorkbookSession
            .OpenAsync(
                stream,
                effectiveOptions,
                limits,
                XlsxTabularWorkbookSession.DefaultDetailedFormulaErrorBudget,
                cancellationToken
            )
            .ConfigureAwait(false);
    }
}

/// <summary>Active multi-sheet <c>.xlsx</c> workbook reading session over a single <see cref="ExcelDataReader" />.</summary>
internal sealed class XlsxTabularWorkbookSession : ITabularWorkbookSession
{
    // A small compressed sheet can hold millions of error cells, so the entry per cell stops here. The value matches
    // the highest DefaultMaxPreviewErrors the import options accept.
    internal const int DefaultDetailedFormulaErrorBudget = 100_000;

    private static readonly SearchValues<char> _ElapsedTimeChars = SearchValues.Create("hHmMsS");

    private readonly ExcelDataReader _reader;
    private readonly TabularLimitsOptions _defaultLimits;
    private readonly TabularReadOptions _defaultOptions;
    private readonly string[] _rawWorksheetNames;
    private readonly string[] _worksheetNames;
    private readonly int _detailedErrorBudget;
    private bool _disposed;

    private XlsxTabularWorkbookSession(
        ExcelDataReader reader,
        TabularLimitsOptions defaultLimits,
        TabularReadOptions defaultOptions,
        string[] rawWorksheetNames,
        string[] worksheetNames,
        int detailedErrorBudget
    )
    {
        _detailedErrorBudget = detailedErrorBudget;
        _reader = reader;
        _defaultLimits = defaultLimits;
        _defaultOptions = defaultOptions;
        _rawWorksheetNames = rawWorksheetNames;
        _worksheetNames = worksheetNames;
    }

    public IReadOnlyList<string> WorksheetNames => _worksheetNames;

    public static async ValueTask<XlsxTabularWorkbookSession> OpenAsync(
        Stream stream,
        TabularReadOptions options,
        TabularLimitsOptions limits,
        int detailedErrorBudget,
        CancellationToken cancellationToken
    )
    {
        var (seekable, ownsStream) = await TabularZipGuard
            .ValidateAndPrepareAsync(stream, limits, cancellationToken)
            .ConfigureAwait(false);

        ExcelDataReader? reader = null;
        try
        {
            // Always use ExcelSchema.NoHeaders and ReadHiddenWorksheets = true so callers can read hidden _meta/_lists
            // sheets, control HeaderRowIndex/StartRow/SkipEmptyRows, and preserve exact 1-based Excel row numbers.
            var excelOptions = new ExcelDataReaderOptions
            {
                Culture = options.Culture,
                OwnsStream = ownsStream,
                Schema = ExcelSchema.NoHeaders,
                ReadHiddenWorksheets = true,
            };

            reader = await ExcelDataReader
                .CreateAsync(seekable, ExcelWorkbookType.ExcelXml, excelOptions, cancellationToken)
                .ConfigureAwait(false);

            var rawNames = reader.WorksheetNames.ToArray();
            var decodedNames = new string[rawNames.Length];
            for (var i = 0; i < rawNames.Length; i++)
            {
                decodedNames[i] = XlsxTabularWriter.DecodeXstring(rawNames[i]);
            }

            return new XlsxTabularWorkbookSession(reader, limits, options, rawNames, decodedNames, detailedErrorBudget);
        }
        catch (Exception ex)
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }
            else if (ownsStream)
            {
                await seekable.DisposeAsync().ConfigureAwait(false);
            }

            if (ex is InvalidDataException or FormatException or XmlException)
            {
                throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
            }

            throw;
        }
    }

    public bool TryGetWorksheetIndex(string sheetName, out int sheetIndex)
    {
        Ensure.NotDisposed(_disposed, this);
        Argument.IsNotNullOrEmpty(sheetName);

        for (var i = 0; i < _worksheetNames.Length; i++)
        {
            if (string.Equals(_worksheetNames[i], sheetName, StringComparison.OrdinalIgnoreCase))
            {
                sheetIndex = i;
                return true;
            }
        }

        sheetIndex = -1;
        return false;
    }

    public ValueTask<ITabularRowReader> OpenWorksheetAsync(
        string sheetName,
        TabularReadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        Argument.IsNotNullOrEmpty(sheetName);
        TabularLimitsOptionsValidator.ValidateOrThrow(options?.Limits, nameof(options));

        if (!TryGetWorksheetIndex(sheetName, out var sheetIndex) || !_TryOpenWorksheet(_rawWorksheetNames[sheetIndex]))
        {
            throw new TabularException(TabularErrors.TabularSheetNotFound(sheetName));
        }

        return _CreateSheetReaderAsync(options ?? _defaultOptions, ownsWorkbookSession: false, cancellationToken);
    }

    public ValueTask<ITabularRowReader> OpenWorksheetAsync(
        int sheetIndex,
        TabularReadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        TabularLimitsOptionsValidator.ValidateOrThrow(options?.Limits, nameof(options));

        if (
            sheetIndex < 0
            || sheetIndex >= _rawWorksheetNames.Length
            || !_TryOpenWorksheet(_rawWorksheetNames[sheetIndex])
        )
        {
            throw new TabularException(
                TabularErrors.TabularSheetNotFound(sheetIndex.ToString(CultureInfo.InvariantCulture))
            );
        }

        return _CreateSheetReaderAsync(options ?? _defaultOptions, ownsWorkbookSession: false, cancellationToken);
    }

    internal ValueTask<ITabularRowReader> OpenConfiguredSheetAndOwnSessionAsync(
        TabularReadOptions options,
        CancellationToken cancellationToken
    )
    {
        if (!string.IsNullOrEmpty(options.SheetName))
        {
            if (
                !TryGetWorksheetIndex(options.SheetName, out var sheetIndex)
                || !_TryOpenWorksheet(_rawWorksheetNames[sheetIndex])
            )
            {
                throw new TabularException(TabularErrors.TabularSheetNotFound(options.SheetName));
            }
        }
        else if (
            options.SheetIndex < 0
            || options.SheetIndex >= _rawWorksheetNames.Length
            || !_TryOpenWorksheet(_rawWorksheetNames[options.SheetIndex])
        )
        {
            throw new TabularException(
                TabularErrors.TabularSheetNotFound(options.SheetIndex.ToString(CultureInfo.InvariantCulture))
            );
        }

        return _CreateSheetReaderAsync(options, ownsWorkbookSession: true, cancellationToken);
    }

    private bool _TryOpenWorksheet(string sheetName)
    {
        try
        {
            return _reader.TryOpenWorksheet(sheetName);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or XmlException)
        {
            throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
        }
    }

    internal static async ValueTask<bool> ReadNextRowAsync(ExcelDataReader reader, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or XmlException)
        {
            throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
        }
    }

    private async ValueTask<ITabularRowReader> _CreateSheetReaderAsync(
        TabularReadOptions options,
        bool ownsWorkbookSession,
        CancellationToken cancellationToken
    )
    {
        var limits = options.Limits ?? _defaultLimits;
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

        string[] headers = [];
        TabularRow? preReadFirstDataRow = null;
        List<TabularRowError> errors = [];
        var hasFoundHeaders = !options.HasHeaderRow;

        while (await ReadNextRowAsync(_reader, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var excelRowNumber = _reader.RowNumber;

            if (options.HasHeaderRow && !hasFoundHeaders)
            {
                if (excelRowNumber < headerRowIndex)
                {
                    continue;
                }

                if (excelRowNumber == headerRowIndex)
                {
                    headers = await _ReadHeadersAsync(_reader, excelRowNumber, limits, options, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                }

                // HeaderRowIndex was empty / absent in the worksheet; synthesize empty headers and keep this row if >= startRow.
                hasFoundHeaders = true;
            }

            if (excelRowNumber < startRow)
            {
                continue;
            }

            var fieldCount = _reader.RowFieldCount;
            if (fieldCount > limits.MaxColumns)
            {
                throw new TabularException(
                    TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns),
                    rowNumber: excelRowNumber
                );
            }

            var (values, isEmpty, formulaErrors) = await ReadRowValuesAsync(
                    _reader,
                    Math.Max(headers.Length, fieldCount),
                    excelRowNumber,
                    limits,
                    options,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (isEmpty && options.SkipEmptyRows)
            {
                continue;
            }

            if (!options.HasHeaderRow)
            {
                headers = _BuildSyntheticHeaders(values.Length);
            }

            // After the synthetic headers exist, so the first row names its columns the same way later rows do.
            AddFormulaErrors(errors, excelRowNumber, headers, formulaErrors, options, _detailedErrorBudget);

            preReadFirstDataRow = new TabularRow(excelRowNumber, headers, values, _BuildHeaderIndex(headers));
            break;
        }

        var headerIndex = _BuildHeaderIndex(headers);
        return new XlsxTabularReader(
            this,
            _reader,
            limits,
            options,
            headers,
            headerIndex,
            startRow,
            preReadFirstDataRow,
            errors,
            ownsWorkbookSession,
            _detailedErrorBudget
        );
    }

    private static async ValueTask<string[]> _ReadHeadersAsync(
        ExcelDataReader reader,
        int excelRowNumber,
        TabularLimitsOptions limits,
        TabularReadOptions options,
        CancellationToken cancellationToken
    )
    {
        var fieldCount = reader.RowFieldCount;
        if (fieldCount > limits.MaxColumns)
        {
            throw new TabularException(TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns));
        }

        var headers = new string[fieldCount];
        long totalChars = 0;
        for (var i = 0; i < fieldCount; i++)
        {
            if (
                await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false)
                || reader.GetExcelDataType(i) == ExcelDataType.Error
            )
            {
                headers[i] = string.Empty;
            }
            else
            {
                var raw = ReadCellText(reader, i, options.Culture) ?? string.Empty;
                totalChars += raw.Length;
                if (totalChars > limits.MaxRecordLength)
                {
                    throw new TabularException(
                        TabularErrors.TabularRecordLengthExceeded(excelRowNumber, limits.MaxRecordLength),
                        rowNumber: excelRowNumber
                    );
                }

                headers[i] = options.TrimWhitespace ? raw.Trim() : raw;
            }
        }

        // Trim trailing empty header columns caused by Excel trailing formatted cells.
        var lastNonEmpty = headers.Length - 1;
        while (lastNonEmpty >= 0 && string.IsNullOrEmpty(headers[lastNonEmpty]))
        {
            lastNonEmpty--;
        }

        return lastNonEmpty == headers.Length - 1 ? headers : headers[..(lastNonEmpty + 1)];
    }

    internal static async ValueTask<(
        string?[] Values,
        bool IsEmpty,
        List<(int Ordinal, string? Token)>? FormulaErrors
    )> ReadRowValuesAsync(
        ExcelDataReader reader,
        int width,
        int excelRowNumber,
        TabularLimitsOptions limits,
        TabularReadOptions options,
        CancellationToken cancellationToken
    )
    {
        var values = new string?[width];
        long totalChars = 0;
        var isEmpty = true;
        List<(int Ordinal, string? Token)>? formulaErrors = null;

        for (var i = 0; i < width; i++)
        {
            string? text;
            if (i >= reader.RowFieldCount || await reader.IsDBNullAsync(i, cancellationToken).ConfigureAwait(false))
            {
                text = null;
            }
            else if (reader.GetExcelDataType(i) == ExcelDataType.Error)
            {
                // The row holds a cell the file's author has to fix, so it is not blank and SkipEmptyRows keeps it.
                (formulaErrors ??= []).Add((i, _ReadErrorToken(reader, i)));
                text = null;
                isEmpty = false;
            }
            else
            {
                text = ReadCellText(reader, i, options.Culture);
                if (text is not null)
                {
                    totalChars += text.Length;
                    if (totalChars > limits.MaxRecordLength)
                    {
                        throw new TabularException(
                            TabularErrors.TabularRecordLengthExceeded(excelRowNumber, limits.MaxRecordLength),
                            rowNumber: excelRowNumber
                        );
                    }

                    if (options.TrimWhitespace)
                    {
                        text = text.Trim();
                    }
                }
            }

            values[i] = text;

            if (!string.IsNullOrWhiteSpace(text))
            {
                isEmpty = false;
            }
        }

        return (values, isEmpty, formulaErrors);
    }

    internal static void AddFormulaErrors(
        List<TabularRowError> errors,
        int excelRowNumber,
        string[] headers,
        List<(int Ordinal, string? Token)>? formulaErrors,
        TabularReadOptions options,
        int detailedErrorBudget
    )
    {
        if (formulaErrors is null)
        {
            return;
        }

        // One string for the row: a broken formula filled down a sheet would otherwise allocate one per cell.
        var message = TabularErrors.TabularFormulaError(excelRowNumber).Message;

        // Past the budget a row still gets its first entry: a row with none would be imported as if its cells were blank.
        var count = errors.Count < detailedErrorBudget ? formulaErrors.Count : 1;

        for (var i = 0; i < count; i++)
        {
            var (ordinal, token) = formulaErrors[i];
            errors.Add(
                new TabularRowError
                {
                    RowNumber = excelRowNumber,
                    Column = ordinal < headers.Length && headers[ordinal].Length > 0 ? headers[ordinal] : null,
                    Code = TabularErrors.Codes.TabularFormulaError,
                    Message = message,
                    RawValue = options.IncludeCellValues ? token : null,
                }
            );
        }
    }

    private static string? _ReadErrorToken(ExcelDataReader reader, int ordinal)
    {
        ExcelErrorCode code;
        try
        {
            code = reader.GetFormulaError(ordinal);
        }
        catch (FormatException)
        {
            // Sylvan knows the seven classic errors only. A newer one, such as #SPILL!, is still a formula error and
            // not a broken archive.
            return null;
        }

        return code switch
        {
            ExcelErrorCode.Null => "#NULL!",
            ExcelErrorCode.DivideByZero => "#DIV/0!",
            ExcelErrorCode.Value => "#VALUE!",
            ExcelErrorCode.Reference => "#REF!",
            ExcelErrorCode.Name => "#NAME?",
            ExcelErrorCode.Number => "#NUM!",
            ExcelErrorCode.NotAvailable => "#N/A",
            _ => null,
        };
    }

    internal static string? ReadCellText(ExcelDataReader reader, int ordinal, CultureInfo culture)
    {
        try
        {
            var dataType = reader.GetExcelDataType(ordinal);
            return dataType switch
            {
                ExcelDataType.Null => null,
                ExcelDataType.String => reader.GetString(ordinal),
                ExcelDataType.Boolean => reader.GetBoolean(ordinal) ? "true" : "false",
                ExcelDataType.DateTime => _FormatDate(reader.GetDateTime(ordinal)),
                ExcelDataType.Numeric => _ReadNumericText(reader, ordinal, culture),
                _ => reader.GetString(ordinal),
            };
        }
        // Sylvan overflows while rounding a typed date in the last instant of year 9999.
        catch (Exception ex)
            when (ex is InvalidDataException or FormatException or XmlException or ArgumentOutOfRangeException)
        {
            throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
        }
    }

    // Excel stores a date as a serial number and only the cell's number format says that it is one.
    private static string _ReadNumericText(ExcelDataReader reader, int ordinal, CultureInfo culture)
    {
        ExcelFormat? format;
        try
        {
            format = reader.GetFormat(ordinal);
        }
        catch (IndexOutOfRangeException)
        {
            // Sylvan does not bounds-check a style index the workbook never declared; such a cell has no format.
            format = null;
        }

        // Sylvan turns a NaN serial into a real date on some processors, so only a finite one is converted.
        if (format is not null && _IsDateFormat(format.Format) && double.IsFinite(reader.GetDouble(ordinal)))
        {
            try
            {
                var date = reader.GetDateTime(ordinal);

                // A serial below 1 under a time kind comes back on 0001-01-01: it names no day.
                if (date.Year > 1)
                {
                    return _FormatDate(date);
                }
            }
            catch (Exception ex) when (ex is InvalidCastException or ArgumentOutOfRangeException)
            {
                // A serial outside the calendar, such as -1, or 60 (the 1900-02-29 that did not exist), stays a number.
            }
        }

        return reader.GetDouble(ordinal).ToString("G", culture);
    }

    // ISO-8601 whatever the read culture is: a culture with another calendar would write a different year.
    private static string _FormatDate(DateTime date) =>
        date.ToString(
            // A UTC or offset value keeps its zone marker even at midnight.
            date is { Kind: DateTimeKind.Unspecified, TimeOfDay.Ticks: 0 }
                ? "yyyy-MM-dd"
                : "O",
            CultureInfo.InvariantCulture
        );

    // Sylvan's own classification reads "_d" or "*m" padding as a date, calls "h:mm d/m/yyyy" a time, and misses a date
    // followed by a "[Red]" section, so the format string is read here.
    private static bool _IsDateFormat(string format)
    {
        var hasMonth = false;
        var hasTime = false;

        for (var i = 0; i < format.Length; i++)
        {
            switch (format[i])
            {
                case '"':
                case '[':
                    var rest = format.AsSpan(i + 1);
                    var length = rest.IndexOf(format[i] == '"' ? '"' : ']');

                    // "[h]", "[mm]" and "[s]" are elapsed time; other brackets are colors, conditions or locales.
                    if (format[i] == '[' && length > 0 && !rest[..length].ContainsAnyExcept(_ElapsedTimeChars))
                    {
                        hasTime = true;
                    }

                    i = length < 0 ? format.Length : i + 1 + length;
                    break;
                // "\x" is a literal x, "_x" pads by the width of x, and "*x" repeats x.
                case '\\':
                case '_':
                case '*':
                    i++;
                    break;
                // The sections after the first format negative numbers, zero and text, never a date serial.
                case ';':
                    i = format.Length;
                    break;
                // Digit placeholders that no date format uses, so "#,##0 AED" stays a number.
                case '#' or '?':
                    return false;
                case 'd' or 'D' or 'y' or 'Y':
                    return true;
                case 'm' or 'M':
                    hasMonth = true;
                    break;
                case 'h' or 'H' or 's' or 'S' or ':':
                    hasTime = true;
                    break;
                default:
                    break;
            }
        }

        // "m" means minutes beside hours or seconds, and a month on its own.
        return hasMonth && !hasTime;
    }

    private static string[] _BuildSyntheticHeaders(int count)
    {
        var headers = new string[count];
        for (var i = 0; i < count; i++)
        {
            headers[i] = $"Column{(i + 1).ToString(CultureInfo.InvariantCulture)}";
        }

        return headers;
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

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _reader.DisposeAsync().ConfigureAwait(false);
    }
}
