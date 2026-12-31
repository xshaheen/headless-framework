// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Tabular;

/// <summary>A single parsed data row streamed from a CSV or <c>.xlsx</c> file.</summary>
public sealed class TabularRow
{
    private readonly IReadOnlyDictionary<string, int> _headerIndex;

    /// <summary>Initializes a parsed row.</summary>
    public TabularRow(
        int rowNumber,
        IReadOnlyList<string> headers,
        IReadOnlyList<string?> values,
        IReadOnlyDictionary<string, int> headerIndex
    )
    {
        Argument.IsPositive(rowNumber);
        Argument.IsNotNull(headers);
        Argument.IsNotNull(values);
        Argument.IsNotNull(headerIndex);

        RowNumber = rowNumber;
        Headers = headers;
        Values = values;
        _headerIndex = headerIndex;
        FieldCount = values.Count;
    }

    /// <summary>
    /// Gets the 1-based file or worksheet row number, counting header rows, blank lines, and skipped or malformed
    /// records before it. In CSV, an Excel <c>sep=</c> directive line is not counted as a row, and a quoted field
    /// spanning multiple lines is one row.
    /// </summary>
    public int RowNumber { get; }

    /// <summary>Gets the column headers in ordinal order.</summary>
    public IReadOnlyList<string> Headers { get; }

    /// <summary>
    /// Gets the raw cell values in ordinal order. An <c>.xlsx</c> date cell holds ISO 8601 text, and a formula error
    /// cell holds <see langword="null" /> unless <see cref="TabularReadOptions.IncludeErrorText" /> is on, and its row
    /// has at least one entry in <see cref="ITabularRowReader.Errors" />. A large enough number of errors stops one entry per cell; see that member.
    /// </summary>
    public IReadOnlyList<string?> Values { get; }

    /// <summary>
    /// Gets how many fields the source row really has, before <see cref="Values" /> is padded to the header width. In
    /// CSV it is the number of fields in the record, and 0 for a blank line. In <c>.xlsx</c> it is the position of the
    /// last cell the worksheet stores for the row, so a stored cell without a value counts, and so does a gap before
    /// it. An <c>.xlsx</c> row can store more trailing cells without a value than <see cref="Values" /> holds.
    /// </summary>
    public int FieldCount { get; init; }

    /// <summary>
    /// Gets whether the source holds this row. It is <see langword="false" /> only for an <c>.xlsx</c> row number that
    /// the worksheet skips, which is returned as an empty row when <see cref="TabularReadOptions.SkipEmptyRows" /> is
    /// <see langword="false" />. A stored row with no cells is <see langword="true" /> with a
    /// <see cref="FieldCount" /> of 0.
    /// </summary>
    public bool IsStored { get; init; } = true;

    /// <summary>
    /// Gets the source text of this CSV record, or <see langword="null" /> unless
    /// <see cref="TabularReadOptions.IncludeRawRecords" /> is on.
    /// </summary>
    public TabularRawRecord? RawRecord { get; init; }

    /// <summary>Gets the raw string value at the zero-based column <paramref name="index" />, or <see langword="null" /> if out of range.</summary>
    public string? GetString(int index) => index >= 0 && index < Values.Count ? Values[index] : null;

    /// <summary>Gets the raw string value for the named column (case-insensitive header match), or <see langword="null" /> when absent.</summary>
    public string? GetString(string columnName)
    {
        Argument.IsNotNull(columnName);

        return _headerIndex.TryGetValue(columnName, out var index) ? GetString(index) : null;
    }

    /// <summary>Attempts to read the raw string value for <paramref name="columnName" />.</summary>
    public bool TryGetString(string columnName, out string? value)
    {
        Argument.IsNotNull(columnName);

        if (_headerIndex.TryGetValue(columnName, out var index) && index >= 0 && index < Values.Count)
        {
            value = Values[index];
            return true;
        }

        value = null;
        return false;
    }
}

/// <summary>A row- or cell-level parse or validation error suitable for problem details reporting.</summary>
public sealed record TabularRowError
{
    /// <summary>1-based file or worksheet row number where the error occurred.</summary>
    public required int RowNumber { get; init; }

    /// <summary>
    /// Column header or logical field name. <see langword="null" /> for a whole-row error, and for a cell error in a
    /// column that has no header.
    /// </summary>
    public string? Column { get; init; }

    /// <summary>Stable machine-readable error code (for example, <c>g:tabular_malformed_record</c> or a domain validation code).</summary>
    public required string Code { get; init; }

    /// <summary>Human-readable localized message describing the failure.</summary>
    public required string Message { get; init; }

    /// <summary>
    /// Raw offending cell or record value. The readers set it only when
    /// <see cref="TabularReadOptions.IncludeCellValues" /> is on, because it may hold personal data.
    /// </summary>
    public string? RawValue { get; init; }
}
