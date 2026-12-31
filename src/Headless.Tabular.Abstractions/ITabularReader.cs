// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Opens guarded, streaming readers over CSV and <c>.xlsx</c> input streams.</summary>
public interface ITabularReader
{
    /// <summary>
    /// Validates format and resource limits (including strict encoding or <c>.xlsx</c> zip budget) and returns a
    /// forward-only <see cref="ITabularRowReader" />.
    /// </summary>
    /// <param name="stream">Readable input stream.</param>
    /// <param name="format">Expected tabular format (<see cref="TabularFormat.Csv" /> or <see cref="TabularFormat.Xlsx" />).</param>
    /// <param name="options">Optional read options (explicit culture, encoding/code page, delimiter, sheet, limits).</param>
    /// <param name="cancellationToken">Token used to cancel opening or pre-scanning the stream.</param>
    /// <returns>A disposable streaming row reader.</returns>
    ValueTask<ITabularRowReader> OpenAsync(
        Stream stream,
        TabularFormat format,
        TabularReadOptions? options = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Forward-only streaming reader over a single CSV file or <c>.xlsx</c> worksheet.</summary>
public interface ITabularRowReader : IAsyncDisposable
{
    /// <summary>Gets the format being read.</summary>
    TabularFormat Format { get; }

    /// <summary>Gets the resolved column headers in ordinal order (synthesized as <c>Column1</c>, ... when <see cref="TabularReadOptions.HasHeaderRow" /> is <see langword="false" />).</summary>
    IReadOnlyList<string> Headers { get; }

    /// <summary>
    /// Gets the parse errors collected so far, in row order: one for each malformed CSV record, which is skipped, and
    /// one for each <c>.xlsx</c> formula error cell, whose row is still returned with a <see langword="null" /> value
    /// at that column, or its error text when <see cref="TabularReadOptions.IncludeErrorText" /> is on. A row's errors are listed before the row is returned.
    /// </summary>
    /// <remarks>
    /// Once the list holds 100,000 formula errors, each later row lists only its first error cell, though every error
    /// cell of the row still reads as <see langword="null" />. A row with an error cell always has at least one entry,
    /// so treat a listed row as bad and do not take an unlisted column of it as blank.
    /// </remarks>
    IReadOnlyList<TabularRowError> Errors { get; }

    /// <summary>
    /// Gets how the CSV text was decoded and split, or <see langword="null" /> when the reader has no CSV source to
    /// describe, such as an <c>.xlsx</c> worksheet. Read it again after the last row to see
    /// <see cref="TabularCsvSource.TrailingText" />.
    /// </summary>
    TabularCsvSource? CsvSource => null;

    /// <summary>Streams data rows forward-only, enforcing row, column, byte, and record-length limits.</summary>
    IAsyncEnumerable<TabularRow> ReadRowsAsync(CancellationToken cancellationToken = default);
}
