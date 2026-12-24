// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Text;
using Headless.Checks;

namespace Headless.Hosting;

/// <summary>
/// Formats a host verb's report the way every built-in verb prints it: one aligned line per row, so a deploy log or a
/// grep reads each row whole.
/// </summary>
[PublicAPI]
public static class HostCommandTable
{
    /// <summary>
    /// Writes one aligned line per row: every column padded to its widest value (the
    /// <paramref name="rightAlignedColumn" /> right-aligned), then the message when there is one, then each detail
    /// indented. Lines end with <c>\n</c> on every platform, and a multi-line message or detail is joined onto one line.
    /// </summary>
    /// <param name="rows">The rows, in print order.</param>
    /// <param name="rightAlignedColumn">The zero-based column to right-align, such as a duration; -1 for none.</param>
    /// <returns>The report; empty when there are no rows.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="rows" /> is <see langword="null" />.</exception>
    public static string Format(IReadOnlyList<HostCommandRow> rows, int rightAlignedColumn = -1)
    {
        Argument.IsNotNull(rows);

        if (rows.Count == 0)
        {
            return "";
        }

        var columnCount = rows.Max(static r => r.Columns.Count);
        var widths = new int[columnCount];

        foreach (var row in rows)
        {
            for (var column = 0; column < row.Columns.Count; column++)
            {
                widths[column] = Math.Max(widths[column], row.Columns[column].Length);
            }
        }

        var builder = new StringBuilder();

        foreach (var row in rows)
        {
            for (var column = 0; column < row.Columns.Count; column++)
            {
                if (column > 0)
                {
                    builder.Append("  ");
                }

                var value = row.Columns[column];
                var last = column == row.Columns.Count - 1 && row.Message.Length == 0;
                builder.Append(
                    column == rightAlignedColumn ? value.PadLeft(widths[column])
                    : last ? value
                    : value.PadRight(widths[column])
                );
            }

            if (row.Message.Length > 0)
            {
                builder.Append("  ").Append(HostCommandLine.SingleLine(row.Message));
            }

            builder.Append('\n');

            foreach (var detail in row.Details ?? [])
            {
                builder.Append("    ").Append(HostCommandLine.SingleLine(detail)).Append('\n');
            }
        }

        return builder.ToString();
    }

    /// <summary>Formats a duration the way every verb prints it, such as <c>42ms</c>.</summary>
    /// <param name="duration">The duration.</param>
    /// <returns>The whole milliseconds followed by <c>ms</c>.</returns>
    public static string Duration(TimeSpan duration) =>
        string.Create(CultureInfo.InvariantCulture, $"{duration.TotalMilliseconds:0}ms");
}

/// <summary>One report line of <see cref="HostCommandTable.Format" />.</summary>
/// <param name="Columns">The aligned columns.</param>
/// <param name="Message">Free text after the columns; empty for none.</param>
/// <param name="Details">Lines printed indented under the row, or <see langword="null" /> for none.</param>
[PublicAPI]
public sealed record HostCommandRow(
    IReadOnlyList<string> Columns,
    string Message = "",
    IReadOnlyList<string>? Details = null
);

/// <summary>Writing helpers the host verbs share.</summary>
internal static class HostCommandLine
{
    /// <summary>Joins a multi-line text onto one line.</summary>
    public static string SingleLine(string text) =>
        text.Contains('\n', StringComparison.Ordinal) || text.Contains('\r', StringComparison.Ordinal)
            ? string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            : text;

    /// <summary>Writes <paramref name="text"/> to <paramref name="writer"/> and flushes it.</summary>
    public static async Task WriteAsync(TextWriter writer, string text, CancellationToken cancellationToken)
    {
        await writer.WriteAsync(text, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}
