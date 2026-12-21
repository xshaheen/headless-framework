// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Opens guarded, streaming readers over CSV and <c>.xlsx</c> input streams.</summary>
[PublicAPI]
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
    [MustDisposeResource]
    ValueTask<ITabularRowReader> OpenAsync(
        Stream stream,
        TabularFormat format,
        TabularReadOptions? options = null,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Forward-only streaming reader over a single CSV file or <c>.xlsx</c> worksheet.</summary>
[PublicAPI]
public interface ITabularRowReader : IAsyncDisposable
{
    /// <summary>Gets the format being read.</summary>
    TabularFormat Format { get; }

    /// <summary>Gets the resolved column headers in ordinal order (synthesized as <c>Column1</c>, ... when <see cref="TabularReadOptions.HasHeaderRow" /> is <see langword="false" />).</summary>
    IReadOnlyList<string> Headers { get; }

    /// <summary>Gets row-level parse errors collected while reading malformed rows.</summary>
    IReadOnlyList<TabularRowError> Errors { get; }

    /// <summary>Streams data rows forward-only, enforcing row, column, byte, and record-length limits.</summary>
    IAsyncEnumerable<TabularRow> ReadRowsAsync(CancellationToken cancellationToken = default);
}
