// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Headless.Tabular.Xlsx;

/// <summary>
/// Forward-only XML of one workbook part. It keeps a single huge node, such as a shared string of 100 MiB, from being
/// loaded past the memory budget.
/// </summary>
internal sealed class XlsxXmlPart : IDisposable
{
    // The parts nest fewer than ten elements deep, and the XML reader keeps every element that is still open.
    private const int _MaxDepth = 64;

    private readonly NodeBudgetStream _stream;
    private readonly BudgetNameTable _names;

    private XlsxXmlPart(NodeBudgetStream stream, BudgetNameTable names, XmlReader xml)
    {
        _stream = stream;
        _names = names;
        Xml = xml;
    }

    public XmlReader Xml { get; }

    public static XlsxXmlPart Open(ZipArchiveEntry entry, XlsxMemoryBudget budget)
    {
        var names = new BudgetNameTable(budget);
        var settings = new XmlReaderSettings
        {
            NameTable = names,
            // Some writers store control characters that XML does not allow.
            CheckCharacters = false,
            CloseInput = true,
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };

        var stream = new NodeBudgetStream(entry.Open(), budget);
        try
        {
            return new XlsxXmlPart(stream, names, XmlReader.Create(stream, settings));
        }
        catch
        {
            stream.Dispose();
            names.Release();
            throw;
        }
    }

    /// <summary>Moves to the next node.</summary>
    public bool Read()
    {
        _stream.StartNode();
        _names.StartNode();
        var isRead = Xml.Read();
        if (Xml.Depth > _MaxDepth)
        {
            throw new InvalidDataException("The XML nests too many elements.");
        }

        return isRead;
    }

    /// <summary>Moves inside the element at <paramref name="depth" />, or returns <see langword="false" /> at its end.</summary>
    public bool ReadInside(int depth) => Read() && Xml.Depth > depth;

    /// <summary>Moves to the end of the current element.</summary>
    public void Skip()
    {
        if (Xml.IsEmptyElement)
        {
            return;
        }

        var depth = Xml.Depth;
        while (ReadInside(depth)) { }
    }

    /// <summary>
    /// Returns whether the reader is at the start of the element <paramref name="localName" /> at this depth. The depth
    /// matters, because extension lists hold elements with the same local names, such as <c>x15:workbookPr</c>.
    /// </summary>
    public bool IsStart(string localName, int depth) => Xml.Depth == depth && IsStart(localName);

    /// <summary>Returns whether the reader is at the start of the element <paramref name="localName" />.</summary>
    public bool IsStart(string localName) =>
        Xml.NodeType == XmlNodeType.Element && string.Equals(Xml.LocalName, localName, StringComparison.Ordinal);

    /// <summary>Returns the attribute with this local name, whatever its namespace is.</summary>
    public string? GetAttribute(string localName)
    {
        string? value = null;
        while (Xml.MoveToNextAttribute())
        {
            if (string.Equals(Xml.LocalName, localName, StringComparison.Ordinal))
            {
                value = Xml.Value;
                break;
            }
        }

        Xml.MoveToElement();

        return value;
    }

    public void Dispose()
    {
        Xml.Dispose();
        _stream.Dispose();
        _names.Release();
    }

    /// <summary>
    /// Counts what <see cref="XmlReader" /> keeps until it closes besides the text: every name it met, and one object
    /// for each attribute of the element that has the most.
    /// </summary>
    private sealed class BudgetNameTable(XlsxMemoryBudget budget) : NameTable
    {
        private const int _EntryOverhead = 40;
        private const int _NodeSize = 200;

        private long _chargedBytes;
        private int _nodeNames;
        private int _maxNodeNames;

        public void StartNode() => _nodeNames = 0;

        public override string Add(string key)
        {
            if (Get(key) is { } name)
            {
                return name;
            }

            _Charge(XlsxMemoryBudget.SizeOf(key.Length) + _EntryOverhead);

            return base.Add(key);
        }

        public override string Add(char[] key, int start, int len)
        {
            // The reader asks for a name once per attribute, also when it is one it has met.
            if (++_nodeNames > _maxNodeNames)
            {
                _maxNodeNames = _nodeNames;
                _Charge(_NodeSize);
            }

            if (Get(key, start, len) is { } name)
            {
                return name;
            }

            _Charge(XlsxMemoryBudget.SizeOf(len) + _EntryOverhead);

            return base.Add(key, start, len);
        }

        public void Release()
        {
            budget.Release(_chargedBytes);
            _chargedBytes = 0;
        }

        private void _Charge(long bytes)
        {
            budget.Charge(bytes);
            _chargedBytes += bytes;
        }
    }

    /// <summary>
    /// Fails when the bytes read for one XML node cannot fit in the budget. <see cref="XmlReader" /> loads some nodes,
    /// such as CDATA and attributes, in one piece, so checking the node after it loads would be too late.
    /// </summary>
    private sealed class NodeBudgetStream(Stream inner, XlsxMemoryBudget budget) : Stream
    {
        // The readers above this stream read ahead of the node they return.
        private const int _ReadAhead = 128 * 1024;

        private long _nodeBytes;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
#pragma warning disable CA1065 // False positive: Stream documents NotSupportedException for a stream that cannot seek.
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
#pragma warning restore CA1065

        public void StartNode() => _nodeBytes = 0;

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = inner.Read(buffer);
            _nodeBytes += read;

            // UTF-8 takes up to three bytes for a character that takes two in memory, so this never overestimates.
            budget.EnsureAvailable((_nodeBytes - _ReadAhead) * 2 / 3);

            return read;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>Reusable buffer that collects cell and shared string text from XML.</summary>
internal sealed class XlsxTextBuffer(XlsxMemoryBudget budget)
{
    private const int _ChunkSize = 1_024;

    private char[] _chars = new char[_ChunkSize];

    public int Length { get; private set; }

    public void Clear() => Length = 0;

    public ReadOnlySpan<char> Slice(int start, int length) => _chars.AsSpan(start, length);

    /// <summary>Appends all character data of the current element, CDATA sections included, and moves to its end.</summary>
    public void AppendElement(XlsxXmlPart part)
    {
        var xml = part.Xml;
        if (xml.IsEmptyElement)
        {
            return;
        }

        var depth = xml.Depth;
        while (part.ReadInside(depth))
        {
            if (
                xml.NodeType
                is not (
                    XmlNodeType.Text
                    or XmlNodeType.CDATA
                    or XmlNodeType.Whitespace
                    or XmlNodeType.SignificantWhitespace
                )
            )
            {
                continue;
            }

            int read;
            do
            {
                _EnsureRoom(_ChunkSize);
                read = xml.ReadValueChunk(_chars, Length, _chars.Length - Length);
                Length += read;
                budget.EnsureAvailable((long)Length * sizeof(char));
            } while (read > 0);
        }
    }

    /// <summary>
    /// Appends the text runs of a shared or inline string without its phonetic guides, and moves to the end of the
    /// string.
    /// </summary>
    public void AppendRichText(XlsxXmlPart part)
    {
        var xml = part.Xml;
        if (xml.IsEmptyElement)
        {
            return;
        }

        var depth = xml.Depth;
        while (part.ReadInside(depth))
        {
            if (part.IsStart("rPh"))
            {
                part.Skip();
            }
            else if (part.IsStart("t"))
            {
                var preserve = xml.XmlSpace == XmlSpace.Preserve;
                var start = Length;
                AppendElement(part);
                if (!preserve)
                {
                    TrimFrom(start);
                }

                _DecodeFrom(start);
            }
        }
    }

    /// <summary>Trims whitespace from both ends of the text after <paramref name="start" />.</summary>
    public void TrimFrom(int start)
    {
        var text = _chars.AsSpan(start, Length - start);
        var trimmed = text.Trim();
        trimmed.CopyTo(text);
        Length = start + trimmed.Length;
    }

    private void _DecodeFrom(int start)
    {
        var text = _chars.AsSpan(start, Length - start);
        if (!text.Contains("_x", StringComparison.Ordinal))
        {
            return;
        }

        // Decoding never makes the text longer.
        var decoded = XlsxTabularWriter.DecodeXstring(text.ToString());
        decoded.CopyTo(text);
        Length = start + decoded.Length;
    }

    private void _EnsureRoom(int count)
    {
        if (_chars.Length - Length < count)
        {
            Array.Resize(ref _chars, Math.Max(_chars.Length * 2, Length + count));
        }
    }
}
