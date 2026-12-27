// Copyright (c) Mahmoud Shaheen. All rights reserved.

using CsvHelper;
using Headless.Checks;

namespace Headless.Tabular.Csv;

/// <summary>
/// Streaming CSV writer wrapping <see cref="CsvWriter" /> (CsvHelper v34) with explicit culture and formula-injection
/// protection defaulting to <see cref="CsvInjection.Escape" /> for spreadsheet safety.
/// </summary>
internal static class CsvTabularWriter
{
    public static async ValueTask WriteAsync(
        Stream destination,
        IReadOnlyList<TabularColumn> columns,
        IAsyncEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions options,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(destination);
        Argument.IsNotNull(columns);
        Argument.IsNotNull(rows);
        Argument.IsNotNull(options);

        var writerOptions = _CreateOptions(options);

        await using var writer = CsvWriter.Create(destination, writerOptions, leaveOpen: true);

        if (options.IncludeHeader && columns.Count > 0)
        {
            foreach (var column in columns)
            {
                writer.WriteField(column.EffectiveHeader);
            }

            await writer.EndRecordAsync(cancellationToken).ConfigureAwait(false);
        }

        await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            _WriteRow(writer, row, columns, options);
            await writer.EndRecordAsync(cancellationToken).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask WriteAsync(
        Stream destination,
        IReadOnlyList<TabularColumn> columns,
        IEnumerable<IReadOnlyList<TabularCellValue>> rows,
        TabularWriteOptions options,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(destination);
        Argument.IsNotNull(columns);
        Argument.IsNotNull(rows);
        Argument.IsNotNull(options);

        var writerOptions = _CreateOptions(options);

        await using var writer = CsvWriter.Create(destination, writerOptions, leaveOpen: true);

        if (options.IncludeHeader && columns.Count > 0)
        {
            foreach (var column in columns)
            {
                writer.WriteField(column.EffectiveHeader);
            }

            await writer.EndRecordAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _WriteRow(writer, row, columns, options);
            await writer.EndRecordAsync(cancellationToken).ConfigureAwait(false);
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static CsvWriterOptions _CreateOptions(TabularWriteOptions options)
    {
        return new CsvWriterOptions
        {
            Separator = CsvDelimiter.Parse(options.Delimiter, nameof(options.Delimiter)),
            HasHeader = options.IncludeHeader,
            FormatProvider = options.Culture,
            WriteByteOrderMark = options.IncludeUtf8Bom,
            Injection = options.FormulaInjection switch
            {
                TabularFormulaInjectionPolicy.None => CsvInjection.None,
                TabularFormulaInjectionPolicy.Escape => CsvInjection.Escape,
                TabularFormulaInjectionPolicy.Strip => CsvInjection.Strip,
                TabularFormulaInjectionPolicy.Throw => CsvInjection.Throw,
                _ => CsvInjection.Escape,
            },
        };
    }

    private static void _WriteRow(
        CsvWriter writer,
        IReadOnlyList<TabularCellValue> row,
        IReadOnlyList<TabularColumn> columns,
        TabularWriteOptions options
    )
    {
        var count = columns.Count > 0 ? columns.Count : row.Count;

        for (var i = 0; i < count; i++)
        {
            var cell = i < row.Count ? row[i] : TabularCellValue.Empty;

            switch (cell.Kind)
            {
                case TabularCellKind.Null:
                    writer.WriteField((string?)null);
                    break;
                case TabularCellKind.Text:
                    writer.WriteField(cell.TextValue);
                    break;
                case TabularCellKind.Integer:
                    writer.WriteField(cell.IntegerValue, default, options.Culture);
                    break;
                case TabularCellKind.Decimal:
                    writer.WriteField(cell.DecimalValue, default, options.Culture);
                    break;
                case TabularCellKind.Double:
                    writer.WriteField(cell.DoubleValue, default, options.Culture);
                    break;
                case TabularCellKind.Boolean:
                    writer.WriteField(cell.BooleanValue);
                    break;
                case TabularCellKind.DateOnly:
                    writer.WriteField(cell.DateOnlyValue.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    break;
                case TabularCellKind.DateTime:
                    writer.WriteField(cell.DateTimeValue, "O".AsSpan(), CultureInfo.InvariantCulture);
                    break;
                case TabularCellKind.DateTimeOffset:
                    writer.WriteField(cell.DateTimeOffsetValue, "O".AsSpan(), CultureInfo.InvariantCulture);
                    break;
                case TabularCellKind.Formula:
                    writer.WriteField("=" + cell.FormulaValue);
                    break;
            }
        }
    }
}
