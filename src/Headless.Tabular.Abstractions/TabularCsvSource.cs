// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;

namespace Headless.Tabular;

/// <summary>Describes how a CSV file was decoded and split into fields.</summary>
public sealed class TabularCsvSource
{
    /// <summary>Gets the encoding the file was decoded with.</summary>
    public required Encoding Encoding { get; init; }

    /// <summary>Gets whether the file starts with a byte order mark. The mark is not part of any record text.</summary>
    public required bool HasByteOrderMark { get; init; }

    /// <summary>Gets the field delimiter: the requested one, the one a <c>sep=</c> line names, or the detected one.</summary>
    public required char Delimiter { get; init; }

    /// <summary>
    /// Gets the source text of the header, or <see langword="null" /> when the file has no header row or
    /// <see cref="TabularReadOptions.IncludeRawRecords" /> is off.
    /// </summary>
    public TabularRawRecord? HeaderRecord { get; init; }

    /// <summary>
    /// Gets the source text the reader skipped after the last returned row, such as blank lines, or an empty string
    /// when there was none. It is <see langword="null" /> until every row has been read, and always when
    /// <see cref="TabularReadOptions.IncludeRawRecords" /> is off.
    /// </summary>
    /// <remarks>
    /// The header text, then each row's text, then this text is exactly the decoded file without its byte order mark.
    /// </remarks>
    public string? TrailingText { get; init; }
}

/// <summary>The source text of one CSV record.</summary>
public sealed class TabularRawRecord
{
    /// <summary>
    /// Gets the text exactly as the file holds it, with its line ending. It begins with any text the reader skipped
    /// before the record, such as a <c>sep=</c> line, rows above the header, or skipped blank lines.
    /// </summary>
    public required string Text { get; init; }

    /// <summary>Gets the index in <see cref="Text" /> where the record begins. It is 0 when nothing was skipped before it.</summary>
    public required int RecordStart { get; init; }

    /// <summary>
    /// Gets the index in <see cref="Text" /> just after each field, quotes included, so the delimiter or the line
    /// ending starts there. It is empty for a blank line.
    /// </summary>
    public required IReadOnlyList<int> FieldEnds { get; init; }
}
