// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>
/// Opens an <c>.xlsx</c> workbook once behind zip-budget and inflated-byte guards so callers can inspect worksheet
/// names and read multiple worksheets (such as hidden metadata sheets and main data sheets) without re-opening or
/// re-buffering the archive.
/// </summary>
[PublicAPI]
public interface ITabularWorkbookReader
{
    /// <summary>
    /// Validates and opens an <c>.xlsx</c> workbook stream once. Disposing the returned
    /// <see cref="ITabularWorkbookSession" /> releases any buffered stream and underlying reader.
    /// </summary>
    ValueTask<ITabularWorkbookSession> OpenAsync(
        Stream stream,
        TabularReadOptions? options = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>
/// Active multi-sheet <c>.xlsx</c> workbook reading session opened by <see cref="ITabularWorkbookReader" />.
/// </summary>
/// <remarks>
/// Worksheets are read sequentially over a single underlying reader cursor; finish enumerating one worksheet before
/// opening another on the same session.
/// </remarks>
[PublicAPI]
public interface ITabularWorkbookSession : IAsyncDisposable
{
    /// <summary>Gets the ordered worksheet names present in the workbook.</summary>
    IReadOnlyList<string> WorksheetNames { get; }

    /// <summary>Returns whether a worksheet with <paramref name="sheetName" /> exists and outputs its zero-based index.</summary>
    bool TryGetWorksheetIndex(string sheetName, out int sheetIndex);

    /// <summary>Opens the named worksheet for forward-only row streaming using optional per-sheet <paramref name="options" />.</summary>
    ValueTask<ITabularRowReader> OpenWorksheetAsync(
        string sheetName,
        TabularReadOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Opens the worksheet at zero-based <paramref name="sheetIndex" /> for forward-only row streaming.</summary>
    ValueTask<ITabularRowReader> OpenWorksheetAsync(
        int sheetIndex,
        TabularReadOptions? options = null,
        CancellationToken cancellationToken = default
    );
}
