// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Streams tabular data as CSV or <c>.xlsx</c> into a destination stream with flat memory.</summary>
[PublicAPI]
public interface ITabularWriter
{
    /// <summary>Writes columns and async-streamed rows to <paramref name="destination" />, supporting non-seekable streams.</summary>
    ValueTask WriteAsync(
        Stream destination,
        TabularFormat format,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions? options = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Writes columns and synchronously enumerated rows to <paramref name="destination" />, supporting non-seekable streams.</summary>
    ValueTask WriteAsync(
        Stream destination,
        TabularFormat format,
        IReadOnlyList<TabularColumn> columns,
        IEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions? options = null,
        CancellationToken cancellationToken = default
    );
}
