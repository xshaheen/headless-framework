// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular;

/// <summary>Streams CSV and <c>.xlsx</c> exports directly to an output stream without requiring blob or database storage.</summary>
[PublicAPI]
public interface ITabularExportService
{
    /// <summary>Streams rows directly into <paramref name="destination" /> (such as an HTTP response body).</summary>
    ValueTask ExportToStreamAsync(
        Stream destination,
        TabularFormat format,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions? options = null,
        CancellationToken cancellationToken = default
    );
}
