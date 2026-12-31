// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using System.Xml;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// Forward-only cursor over the rows of one worksheet. It returns every row number up to the last row that has a
/// value, the ones the worksheet skips included, and keeps only the current row.
/// </summary>
internal sealed class XlsxWorksheetReader : IDisposable
{
    private const int _MaxColumns = 16_384;

    private readonly XlsxXmlPart _part;
    private readonly XlsxTextBuffer _text;
    private readonly bool _skipEmptyRows;
    private readonly bool _includeTrailingEmptyRows;
    private readonly int _startRow;
    private readonly int _maxRows;
    private readonly char[] _attribute = new char[16];

    // Stored rows without a value, held until a later row shows that they are not trailing.
    private readonly Queue<(int Number, int FieldCount)> _emptyRows = new();

    private XlsxCell[] _cells = [];
    private int _cellCount;
    private int _valueWidth;
    private int _parsedNumber;
    private bool _isParsedRowPending;
    private bool _hasSeenRow;
    private bool _followsGap;
    private bool _isInSheetData;

    public XlsxWorksheetReader(
        XlsxXmlPart part,
        XlsxMemoryBudget budget,
        TabularReadOptions options,
        int startRow,
        int maxRows
    )
    {
        _part = part;
        _text = new XlsxTextBuffer(budget);
        _skipEmptyRows = options.SkipEmptyRows;
        _includeTrailingEmptyRows = options.IncludeTrailingEmptyRows && !options.SkipEmptyRows;
        _startRow = startRow;
        _maxRows = maxRows;

        while (part.Read())
        {
            if (part.IsStart("sheetData", depth: 1))
            {
                _isInSheetData = !part.Xml.IsEmptyElement;
                break;
            }
        }
    }

    /// <summary>Gets the one-based number of the current row.</summary>
    public int RowNumber { get; private set; }

    /// <summary>Gets the number of columns to read from the current row.</summary>
    public int Width { get; private set; }

    /// <summary>Gets the position of the last cell the worksheet stores for the current row.</summary>
    public int FieldCount { get; private set; }

    /// <summary>Gets whether the worksheet stores the current row.</summary>
    public bool IsStored { get; private set; }

    public bool Read(CancellationToken cancellationToken)
    {
        if (!_isParsedRowPending && !_ParseNextRow(cancellationToken))
        {
            return false;
        }

        // Caller skips the empty rows of a gap anyway, and a gap can be a million rows.
        RowNumber = _skipEmptyRows ? _parsedNumber : RowNumber + 1;

        if (RowNumber < _parsedNumber)
        {
            Width = 0;
            IsStored = _emptyRows.TryPeek(out var empty) && empty.Number == RowNumber;
            FieldCount = IsStored ? empty.FieldCount : 0;
            if (IsStored)
            {
                _emptyRows.Dequeue();
            }

            return true;
        }

        _isParsedRowPending = false;
        IsStored = true;
        FieldCount = _cellCount;

        // Cells without a value at the end of a row do not widen it, except in a row that follows a gap.
        Width =
            _valueWidth == 0 ? 0
            : _followsGap ? _cellCount
            : _valueWidth;

        return true;
    }

    public XlsxCell GetCell(int index) => index < Width ? _cells[index] : default;

    public ReadOnlySpan<char> GetText(XlsxCell cell) => _text.Slice(cell.TextStart, cell.TextLength);

    public void Dispose() => _part.Dispose();

    private bool _ParseNextRow(CancellationToken cancellationToken)
    {
        while (_MoveToRow())
        {
            // A sheet can store a million rows without a value, and the caller sees none of them.
            cancellationToken.ThrowIfCancellationRequested();
            _ParseRow();
            var isFirst = !_hasSeenRow;
            _hasSeenRow = true;
            _followsGap = !isFirst && _parsedNumber > RowNumber + 1;

            // The first stored row is returned even when nothing follows it.
            if (_valueWidth > 0 || isFirst || _includeTrailingEmptyRows)
            {
                _isParsedRowPending = true;
                return true;
            }

            // One more than the caller accepts is enough: it stops at the row limit before it needs the rest.
            if (!_skipEmptyRows && _parsedNumber >= _startRow && _emptyRows.Count <= _maxRows)
            {
                _emptyRows.Enqueue((_parsedNumber, _cellCount));
            }
        }

        return false;
    }

    private bool _MoveToRow()
    {
        while (_part.Read())
        {
            if (_isInSheetData && _part.IsStart("row", depth: 2))
            {
                return true;
            }

            // Form controls after the data have "row" elements of their own.
            if (_part.Xml is { NodeType: XmlNodeType.EndElement, LocalName: "sheetData" })
            {
                _isInSheetData = false;
            }
        }

        return false;
    }

    private void _ParseRow()
    {
        var xml = _part.Xml;
        _text.Clear();
        Array.Clear(_cells, 0, _cellCount);
        _cellCount = 0;
        _valueWidth = 0;

        var number = 0;
        while (xml.MoveToNextAttribute())
        {
            if (xml is { LocalName: "r", Prefix.Length: 0 })
            {
                number = _ReadNumberAttribute();
            }
        }

        xml.MoveToElement();
        if (_parsedNumber == int.MaxValue)
        {
            throw new InvalidDataException("The worksheet has too many rows.");
        }

        // The number is optional, and Excel never writes one that goes back.
        _parsedNumber = Math.Max(number, _parsedNumber + 1);

        if (xml.IsEmptyElement)
        {
            return;
        }

        var depth = xml.Depth;
        var column = -1;
        while (_part.ReadInside(depth))
        {
            if (_part.IsStart("c", depth + 1))
            {
                column = _ParseCell(column + 1);
            }
        }
    }

    private int _ParseCell(int column)
    {
        var xml = _part.Xml;
        var type = XlsxCellType.Number;
        var style = 0;

        while (xml.MoveToNextAttribute())
        {
            // A namespace declaration such as xmlns:s has the local name of a cell attribute.
            if (xml.Prefix.Length > 0)
            {
                continue;
            }

            switch (xml.LocalName)
            {
                case "r":
                    column = _ParseColumn(_ReadAttribute(), column);
                    break;
                case "t":
                    type = _ParseType(_ReadAttribute());
                    break;
                case "s":
                    style = _ReadNumberAttribute();
                    break;
            }
        }

        xml.MoveToElement();

        if (column >= _MaxColumns)
        {
            _part.Skip();
            return column;
        }

        if (column >= _cells.Length)
        {
            Array.Resize(ref _cells, Math.Min(_MaxColumns, Math.Max(column + 1, Math.Max(16, _cells.Length * 2))));
        }

        _cellCount = Math.Max(_cellCount, column + 1);
        var start = _text.Length;
        var hasValue = !xml.IsEmptyElement && _ReadValue(type);
        _cells[column] = new XlsxCell(
            hasValue ? type : XlsxCellType.Empty,
            style,
            start,
            hasValue ? _text.Length - start : 0
        );

        if (hasValue)
        {
            _valueWidth = Math.Max(_valueWidth, column + 1);
        }

        return column;
    }

    // Reads the cell to its end and returns whether it holds a value.
    private bool _ReadValue(XlsxCellType type)
    {
        var depth = _part.Xml.Depth;
        var start = _text.Length;
        var hasValue = false;

        while (_part.ReadInside(depth))
        {
            if (hasValue)
            {
                continue;
            }

            if (type == XlsxCellType.InlineText)
            {
                if (_part.IsStart("is", depth + 1))
                {
                    _text.AppendRichText(_part);
                    hasValue = true;
                }
            }
            else if (_part.IsStart("v", depth + 1))
            {
                var preserve = _part.Xml.XmlSpace == XmlSpace.Preserve;
                _text.AppendElement(_part);
                hasValue = !_text.Slice(start, _text.Length - start).IsWhiteSpace();
                if (type == XlsxCellType.Text && !preserve)
                {
                    _text.TrimFrom(start);
                }
            }
        }

        return hasValue;
    }

    private ReadOnlySpan<char> _ReadAttribute() =>
        _attribute.AsSpan(0, _part.Xml.ReadValueChunk(_attribute, 0, _attribute.Length));

    private int _ReadNumberAttribute() =>
        int.TryParse(_ReadAttribute(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0;

    private static int _ParseColumn(ReadOnlySpan<char> reference, int fallback)
    {
        var column = 0;
        var letters = 0;
        // Three letters reach the last column, so a fourth is already past it.
        while (letters < reference.Length && letters < 4 && reference[letters] is >= 'A' and <= 'Z')
        {
            column = (column * 26) + reference[letters] - 'A' + 1;
            letters++;
        }

        return letters == 0 ? fallback : column - 1;
    }

    private static XlsxCellType _ParseType(ReadOnlySpan<char> type) =>
        type switch
        {
            "" or "n" => XlsxCellType.Number,
            "s" => XlsxCellType.SharedText,
            "str" => XlsxCellType.Text,
            "inlineStr" => XlsxCellType.InlineText,
            "b" => XlsxCellType.Boolean,
            "e" => XlsxCellType.Error,
            "d" => XlsxCellType.Date,
            _ => throw new InvalidDataException("A cell has an unknown type."),
        };
}

internal enum XlsxCellType
{
    Empty = 0,
    Number = 1,
    Text = 2,
    SharedText = 3,
    InlineText = 4,
    Boolean = 5,
    Error = 6,
    Date = 7,
}

/// <summary>One cell of the current row. Its text stays valid until the next row is read.</summary>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct XlsxCell(XlsxCellType Type, int StyleIndex, int TextStart, int TextLength);
