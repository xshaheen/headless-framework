// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// The shared strings of a workbook, loaded in order and only as far as the cells read so far point. Each string
/// counts against the memory budget while it loads.
/// </summary>
internal sealed class XlsxSharedStrings(ZipArchiveEntry? entry, XlsxMemoryBudget budget) : IDisposable
{
    private readonly List<string> _strings = [];
    private XlsxTextBuffer? _text;
    private XlsxXmlPart? _part;
    private long _chargedBytes;

    public string Get(int index)
    {
        if (index >= _strings.Count)
        {
            _LoadThrough(index);
        }

        return _strings[index];
    }

    public void Dispose() => _part?.Dispose();

    private void _LoadThrough(int index)
    {
        if (entry is null)
        {
            throw new InvalidDataException("The workbook has no shared strings.");
        }

        try
        {
            _part ??= XlsxXmlPart.Open(entry, budget);
            _text ??= new XlsxTextBuffer(budget);

            while (index >= _strings.Count)
            {
                if (!_part.Read())
                {
                    throw new InvalidDataException("A cell points past the last shared string.");
                }

                if (!_part.IsStart("si", depth: 1))
                {
                    continue;
                }

                _text.Clear();
                _text.AppendRichText(_part);
                var bytes = XlsxMemoryBudget.SizeOf(_text.Length);
                budget.Charge(bytes);
                _chargedBytes += bytes;
                _strings.Add(_text.Slice(0, _text.Length).ToString());
            }
        }
        catch
        {
            // The XML stopped inside a string. Start over next time, or later strings would take the wrong index.
            _part?.Dispose();
            _part = null;
            _text = null;
            _strings.Clear();
            budget.Release(_chargedBytes);
            _chargedBytes = 0;
            throw;
        }
    }
}
