// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Tabular.Csv;
using Headless.Tabular.Xlsx;
using Microsoft.Extensions.Options;

namespace Headless.Tabular;

/// <summary>Dispatches guarded streaming tabular reads to the CSV or <c>.xlsx</c> reader.</summary>
internal sealed class TabularReader(IOptions<TabularOptions> options) : ITabularReader
{
    // Settable so a test reaches the budget without a workbook of 100,000 error cells.
    internal int DetailedFormulaErrorBudget { get; set; } =
        XlsxTabularWorkbookSession.DefaultDetailedFormulaErrorBudget;

    public async ValueTask<ITabularRowReader> OpenAsync(
        Stream stream,
        TabularFormat format,
        TabularReadOptions? readOptions = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(stream);
        Argument.CanRead(stream);
        TabularLimitsOptionsValidator.ValidateOrThrow(readOptions?.Limits, nameof(readOptions));

        var effectiveOptions = readOptions ?? new TabularReadOptions();
        Argument.IsInEnum(effectiveOptions.QuoteMode, paramName: nameof(TabularReadOptions.QuoteMode));
        var limits = effectiveOptions.Limits ?? options.Value.Limits;

        return format switch
        {
            TabularFormat.Csv when effectiveOptions.QuoteMode == TabularQuoteMode.Tolerant =>
                await CsvTolerantTabularReader
                    .OpenAsync(stream, effectiveOptions, limits, cancellationToken)
                    .ConfigureAwait(false),
            TabularFormat.Csv => await CsvTabularReader
                .OpenAsync(stream, effectiveOptions, limits, cancellationToken)
                .ConfigureAwait(false),
            TabularFormat.Xlsx => await XlsxTabularReader
                .OpenAsync(stream, effectiveOptions, limits, DetailedFormulaErrorBudget, cancellationToken)
                .ConfigureAwait(false),
            _ => throw new TabularException(TabularErrors.TabularUnsupportedFormat(format.ToString())),
        };
    }
}
