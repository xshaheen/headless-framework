// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using System.Xml;
using Headless.Checks;
using Headless.Tabular.Guards;
using Microsoft.Extensions.Options;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// Guarded forward-only <c>.xlsx</c> worksheet reader reporting actual 1-based Excel row numbers with
/// <c>HeaderRowIndex</c>, <c>StartRow</c>, and <c>SkipEmptyRows</c> support.
/// </summary>
internal sealed class XlsxTabularReader : ITabularRowReader
{
    private readonly XlsxTabularWorkbookSession _workbookSession;
    private readonly XlsxWorksheetReader _reader;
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
        XlsxWorksheetReader reader,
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
            return session.OpenConfiguredSheetAndOwnSession(options, cancellationToken);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

#pragma warning disable CS1998 // Fix would make it worse: the archive is in memory or a seekable file, and XmlReader's async calls cost more than the synchronous reads they replace.
    public async IAsyncEnumerable<TabularRow> ReadRowsAsync(
#pragma warning restore CS1998
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);

        var dataRowCount = 0;

        if (_preReadFirstDataRow is { } first)
        {
            _preReadFirstDataRow = null;
            dataRowCount++;
            yield return first;
        }

        while (_workbookSession.ReadNextRow(_reader, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var excelRowNumber = _reader.RowNumber;
            if (excelRowNumber < _startRow)
            {
                continue;
            }

            var (values, isEmpty, formulaErrors) = _workbookSession.ReadRowValues(
                _reader,
                _headers.Length,
                _limits,
                _options
            );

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

            yield return XlsxTabularWorkbookSession.CreateRow(_reader, _headers, values, _headerIndex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reader.Dispose();
        if (_ownsWorkbookSession)
        {
            await _workbookSession.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Multi-sheet <c>.xlsx</c> workbook reader behind <see cref="TabularZipGuard" /> so callers can inspect worksheet names and read multiple sheets without re-opening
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

/// <summary>Active multi-sheet <c>.xlsx</c> workbook reading session over a single <see cref="XlsxWorkbook" />.</summary>
internal sealed class XlsxTabularWorkbookSession : ITabularWorkbookSession
{
    // A small compressed sheet can hold millions of error cells, so the entry per cell stops here. The value matches
    // the highest DefaultMaxPreviewErrors the import options accept.
    internal const int DefaultDetailedFormulaErrorBudget = 100_000;

    private readonly XlsxWorkbook _workbook;
    private readonly TabularLimitsOptions _defaultLimits;
    private readonly TabularReadOptions _defaultOptions;
    private readonly string[] _worksheetNames;
    private readonly int _detailedErrorBudget;
    private bool _disposed;

    private XlsxTabularWorkbookSession(
        XlsxWorkbook workbook,
        TabularLimitsOptions defaultLimits,
        TabularReadOptions defaultOptions,
        int detailedErrorBudget
    )
    {
        _detailedErrorBudget = detailedErrorBudget;
        _workbook = workbook;
        _defaultLimits = defaultLimits;
        _defaultOptions = defaultOptions;
        _worksheetNames = [.. workbook.Sheets.Select(static sheet => sheet.Name)];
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

        try
        {
            var budget = new XlsxMemoryBudget { Limit = limits.MaxRetainedBytes };
            if (ownsStream)
            {
                budget.Charge(seekable.Length);
            }

            var workbook = XlsxWorkbook.Open(seekable, ownsStream, budget);

            return new XlsxTabularWorkbookSession(workbook, limits, options, detailedErrorBudget);
        }
        catch (Exception ex)
        {
            if (ownsStream)
            {
                await seekable.DisposeAsync().ConfigureAwait(false);
            }

            if (_IsInvalidContent(ex))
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

        return ValueTask.FromResult<ITabularRowReader>(
            _OpenSheet(sheetName, options ?? _defaultOptions, ownsWorkbookSession: false, cancellationToken)
        );
    }

    public ValueTask<ITabularRowReader> OpenWorksheetAsync(
        int sheetIndex,
        TabularReadOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(_disposed, this);
        TabularLimitsOptionsValidator.ValidateOrThrow(options?.Limits, nameof(options));

        return ValueTask.FromResult<ITabularRowReader>(
            _OpenSheet(sheetIndex, options ?? _defaultOptions, ownsWorkbookSession: false, cancellationToken)
        );
    }

    internal ITabularRowReader OpenConfiguredSheetAndOwnSession(
        TabularReadOptions options,
        CancellationToken cancellationToken
    ) =>
        string.IsNullOrEmpty(options.SheetName)
            ? _OpenSheet(options.SheetIndex, options, ownsWorkbookSession: true, cancellationToken)
            : _OpenSheet(options.SheetName, options, ownsWorkbookSession: true, cancellationToken);

    internal bool ReadNextRow(XlsxWorksheetReader reader, CancellationToken cancellationToken)
    {
        Ensure.NotDisposed(_disposed, this);

        try
        {
            return reader.Read(cancellationToken);
        }
        catch (Exception ex) when (_IsInvalidContent(ex))
        {
            throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
        }
    }

    private XlsxTabularReader _OpenSheet(
        string sheetName,
        TabularReadOptions options,
        bool ownsWorkbookSession,
        CancellationToken cancellationToken
    ) =>
        TryGetWorksheetIndex(sheetName, out var sheetIndex)
        && _TryOpenSheet(sheetIndex, options, ownsWorkbookSession, cancellationToken) is { } reader
            ? reader
            : throw new TabularException(TabularErrors.TabularSheetNotFound(sheetName));

    private XlsxTabularReader _OpenSheet(
        int sheetIndex,
        TabularReadOptions options,
        bool ownsWorkbookSession,
        CancellationToken cancellationToken
    ) =>
        sheetIndex >= 0
        && sheetIndex < _worksheetNames.Length
        && _TryOpenSheet(sheetIndex, options, ownsWorkbookSession, cancellationToken) is { } reader
            ? reader
            : throw new TabularException(
                TabularErrors.TabularSheetNotFound(sheetIndex.ToString(CultureInfo.InvariantCulture))
            );

    private XlsxTabularReader? _TryOpenSheet(
        int sheetIndex,
        TabularReadOptions options,
        bool ownsWorkbookSession,
        CancellationToken cancellationToken
    )
    {
        var limits = options.Limits ?? _defaultLimits;
        var startRow = TabularHeaders.ResolveStartRow(options);
        _workbook.Budget.Limit = limits.MaxRetainedBytes;

        XlsxXmlPart? part = null;
        try
        {
#pragma warning disable CA2000 // False positive: the returned reader owns the part, and the catch block disposes it on failure.
            part = _workbook.OpenSheet(sheetIndex);
#pragma warning restore CA2000

            return part is null
                ? null
                : _CreateSheetReader(
                    new XlsxWorksheetReader(part, _workbook.Budget, options, startRow, limits.MaxRows),
                    limits,
                    options,
                    startRow,
                    ownsWorkbookSession,
                    cancellationToken
                );
        }
        catch (Exception ex)
        {
            part?.Dispose();

            if (_IsInvalidContent(ex))
            {
                throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
            }

            throw;
        }
    }

    private XlsxTabularReader _CreateSheetReader(
        XlsxWorksheetReader reader,
        TabularLimitsOptions limits,
        TabularReadOptions options,
        int startRow,
        bool ownsWorkbookSession,
        CancellationToken cancellationToken
    )
    {
        string[] headers = [];
        TabularRow? preReadFirstDataRow = null;
        List<TabularRowError> errors = [];

        while (ReadNextRow(reader, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (options.HasHeaderRow && reader.RowNumber <= options.HeaderRowIndex)
            {
                if (reader.RowNumber < options.HeaderRowIndex)
                {
                    continue;
                }

                headers = _ReadHeaders(reader, limits, options);
                break;
            }

            // Past an absent header row the headers stay empty, and this row is data like any other.
            if (reader.RowNumber < startRow)
            {
                continue;
            }

            var (values, isEmpty, formulaErrors) = ReadRowValues(reader, headers.Length, limits, options);

            if (isEmpty && options.SkipEmptyRows)
            {
                continue;
            }

            if (!options.HasHeaderRow)
            {
                headers = TabularHeaders.Synthesize(values.Length);
            }

            // After the synthetic headers exist, so the first row names its columns the same way later rows do.
            AddFormulaErrors(errors, reader.RowNumber, headers, formulaErrors, options, _detailedErrorBudget);

            preReadFirstDataRow = CreateRow(reader, headers, values, TabularHeaders.BuildIndex(headers));
            break;
        }

        return new XlsxTabularReader(
            this,
            reader,
            limits,
            options,
            headers,
            TabularHeaders.BuildIndex(headers),
            startRow,
            preReadFirstDataRow,
            errors,
            ownsWorkbookSession,
            _detailedErrorBudget
        );
    }

    private string[] _ReadHeaders(XlsxWorksheetReader reader, TabularLimitsOptions limits, TabularReadOptions options)
    {
        var (values, _, formulaErrors) = ReadRowValues(reader, minimumWidth: 0, limits, options);

        // An error is not a column name, also when IncludeErrorText returns its text for data cells.
        foreach (var (ordinal, _) in formulaErrors ?? [])
        {
            values[ordinal] = null;
        }

        // Trim trailing empty header columns caused by Excel trailing formatted cells.
        var count = values.Length;
        while (count > 0 && string.IsNullOrEmpty(values[count - 1]))
        {
            count--;
        }

        var headers = new string[count];
        for (var i = 0; i < count; i++)
        {
            headers[i] = values[i] ?? "";
        }

        return headers;
    }

    internal static TabularRow CreateRow(
        XlsxWorksheetReader reader,
        string[] headers,
        string?[] values,
        Dictionary<string, int> headerIndex
    ) =>
        new(reader.RowNumber, headers, values, headerIndex)
        {
            FieldCount = reader.FieldCount,
            IsStored = reader.IsStored,
        };

    internal (string?[] Values, bool IsEmpty, List<(int Ordinal, string? Token)>? FormulaErrors) ReadRowValues(
        XlsxWorksheetReader reader,
        int minimumWidth,
        TabularLimitsOptions limits,
        TabularReadOptions options
    )
    {
        var width = Math.Max(minimumWidth, reader.Width);
        if (width > limits.MaxColumns)
        {
            throw new TabularException(
                TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns),
                rowNumber: reader.RowNumber
            );
        }

        var values = new string?[width];
        long totalChars = 0;
        var isEmpty = true;
        List<(int Ordinal, string? Token)>? formulaErrors = null;

        for (var i = 0; i < reader.Width; i++)
        {
            var cell = reader.GetCell(i);
            string? text;
            if (cell.Type == XlsxCellType.Error)
            {
                var token = reader.GetText(cell).ToString();
                (formulaErrors ??= []).Add((i, _IsClassicError(token) ? token : null));
                text = options.IncludeErrorText ? token : null;

                // The row holds a cell the file's author has to fix, so it is not blank and SkipEmptyRows keeps it.
                isEmpty = false;
            }
            else
            {
                text = _ReadCellText(reader, cell, options);
            }

            if (text is null)
            {
                continue;
            }

            totalChars += text.Length;
            if (totalChars > limits.MaxRecordLength)
            {
                throw new TabularException(
                    TabularErrors.TabularRecordLengthExceeded(reader.RowNumber, limits.MaxRecordLength),
                    rowNumber: reader.RowNumber
                );
            }

            values[i] = options.TrimWhitespace ? text.Trim() : text;
            isEmpty = isEmpty && string.IsNullOrWhiteSpace(text);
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

    private string? _ReadCellText(XlsxWorksheetReader reader, XlsxCell cell, TabularReadOptions options)
    {
        try
        {
            return XlsxCellText.Read(reader, cell, _workbook, options);
        }
        catch (Exception ex) when (_IsInvalidContent(ex))
        {
            throw new TabularException(TabularErrors.TabularInvalidArchive(), ex);
        }
    }

    // TabularRowError.RawValue lists only these seven. Newer errors, such as #SPILL!, are reported without a value.
    private static bool _IsClassicError(string token) =>
        token is "#NULL!" or "#DIV/0!" or "#VALUE!" or "#REF!" or "#NAME?" or "#NUM!" or "#N/A";

    private static bool _IsInvalidContent(Exception ex) =>
        ex is InvalidDataException or FormatException or OverflowException or XmlException;

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _workbook.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
