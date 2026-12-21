// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Tabular.Export;

/// <summary>Streams CSV and <c>.xlsx</c> exports directly to an output stream without requiring blob or database storage.</summary>
internal sealed class TabularExportService(ITabularWriter writer) : ITabularExportService
{
    public ValueTask ExportToStreamAsync(
        Stream destination,
        TabularFormat format,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        return writer.WriteAsync(destination, format, columns, rows, options, cancellationToken);
    }
}
