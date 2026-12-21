// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tabular.Csv;
using Headless.Tabular.Xlsx;

namespace Headless.Tabular;

/// <summary>Dispatches streaming tabular writes to the CSV or <c>.xlsx</c> writer.</summary>
internal sealed class TabularWriter : ITabularWriter
{
    public ValueTask WriteAsync(
        Stream destination,
        TabularFormat format,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(destination);
        Argument.IsNotNull(columns);
        Argument.IsNotNull(rows);

        var effective = options ?? new TabularWriteOptions();

        return format switch
        {
            TabularFormat.Csv => CsvTabularWriter.WriteAsync(destination, columns, rows, effective, cancellationToken),
            TabularFormat.Xlsx => XlsxTabularWriter.WriteAsync(
                destination,
                columns,
                rows,
                effective,
                cancellationToken
            ),
            _ => throw new TabularException(TabularErrors.TabularUnsupportedFormat(format.ToString())),
        };
    }

    public ValueTask WriteAsync(
        Stream destination,
        TabularFormat format,
        IReadOnlyList<TabularColumn> columns,
        IEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions? options = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(destination);
        Argument.IsNotNull(columns);
        Argument.IsNotNull(rows);

        var effective = options ?? new TabularWriteOptions();

        return format switch
        {
            TabularFormat.Csv => CsvTabularWriter.WriteAsync(destination, columns, rows, effective, cancellationToken),
            TabularFormat.Xlsx => XlsxTabularWriter.WriteAsync(
                destination,
                columns,
                rows,
                effective,
                cancellationToken
            ),
            _ => throw new TabularException(TabularErrors.TabularUnsupportedFormat(format.ToString())),
        };
    }
}
