// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Compression;
using System.Text;
using Headless.IO;
using Headless.Media.Indexing;
using Headless.Testing.Tests;

namespace Tests;

public sealed class PdfMediaFileTextProviderTests : TestBase
{
    private readonly PdfMediaFileTextProvider _sut = new();

    [Fact]
    public async Task should_extract_text_from_real_pdf_file_when_get_text_async()
    {
        // given
        var separator = Path.DirectorySeparatorChar;
        var pdfFilePath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            $"..{separator}..{separator}..{separator}Files{separator}TestPdf.pdf"
        );
        await using var fileStream = File.OpenRead(pdfFilePath);

        // when
        var result = await _sut.GetTextAsync(fileStream, cancellationToken: AbortToken);

        // then
        await Verify(result).UseDirectory("Snapshots");
    }

    [Fact]
    public async Task should_extract_the_same_text_from_a_non_seekable_stream_of_known_length()
    {
        // given
        var separator = Path.DirectorySeparatorChar;
        var pdfFilePath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            $"..{separator}..{separator}..{separator}Files{separator}TestPdf.pdf"
        );
        await using var seekable = File.OpenRead(pdfFilePath);
        var expected = await _sut.GetTextAsync(seekable, cancellationToken: AbortToken);
        await using var nonSeekable = new NonSeekableStream(File.OpenRead(pdfFilePath));

        // when
        var result = await _sut.GetTextAsync(nonSeekable, new FileInfo(pdfFilePath).Length, AbortToken);

        // then
        result.Should().Be(expected);
    }

    [Fact]
    public async Task should_refuse_a_non_seekable_stream_past_the_buffer_limit()
    {
        // given: 101 MiB, just past the 100 MiB the provider buffers
        await using var stream = new ZeroStream(101L * 1024 * 1024);

        // when
        var act = async () => await _sut.GetTextAsync(stream, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task should_extract_text_from_a_flate_encoded_page_within_the_decode_limit()
    {
        // given: a page whose content stream is Flate-encoded, as almost every real PDF's is
        await using var pdf = _PdfWithFlatePage(static zlib =>
            zlib.Write("BT /F1 12 Tf 72 712 Td (Bounded hello) Tj ET"u8)
        );

        // when
        var result = await _sut.GetTextAsync(pdf, cancellationToken: AbortToken);

        // then
        result.Should().Be("Bounded hello");
    }

    [Fact]
    public async Task should_refuse_a_flate_stream_that_inflates_past_the_decode_limit()
    {
        // given: about 100 KiB of PDF whose page content inflates to 101 MiB, just past the 100 MiB limit
        await using var pdf = _PdfWithFlatePage(static zlib =>
        {
            var spaces = new byte[1024 * 1024];
            spaces.AsSpan().Fill((byte)' ');

            for (var i = 0; i < 101; i++)
            {
                zlib.Write(spaces);
            }
        });
        pdf.Length.Should().BeLessThan(1024 * 1024);

        // when
        var act = async () => await _sut.GetTextAsync(pdf, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*Flate*");
    }

    [Fact]
    public async Task should_extract_text_from_an_lzw_encoded_page_within_the_decode_limit()
    {
        // given: a page whose content stream is LZW-encoded, as some PDF 1.0 and 1.1 writers produced
        var codes = LzwTestEncoder.Compress("BT /F1 12 Tf 72 712 Td (Bounded hello) Tj ET"u8);
        await using var pdf = _PdfWithPage(
            LzwTestEncoder.Pack([LzwTestEncoder.ClearTable, .. codes, LzwTestEncoder.EndOfData]),
            "/LZWDecode"
        );

        // when
        var result = await _sut.GetTextAsync(pdf, cancellationToken: AbortToken);

        // then
        result.Should().Be("Bounded hello");
    }

    [Fact]
    public async Task should_refuse_an_lzw_stream_that_decodes_past_the_decode_limit()
    {
        // given: about 40 KiB of PDF whose page content decodes to 101 MiB, just past the 100 MiB limit
        var encoded = LzwTestEncoder.Pack(LzwTestEncoder.Bomb((byte)' ', 101L * 1024 * 1024));
        await using var pdf = _PdfWithPage(encoded, "/LZWDecode");
        pdf.Length.Should().BeLessThan(64 * 1024);

        // when
        var act = async () => await _sut.GetTextAsync(pdf, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*LZW*");
    }

    [Fact]
    public async Task should_refuse_a_chained_flate_and_run_length_stream_past_the_decode_limit()
    {
        // given: Flate inflates to ~1.6 MiB of (0x81, ' ') pairs (well under 100 MiB), which RunLength expands 64x to ~102 MiB
        const int pairs = 825_000; // 825,000 * 128 = 105,600,000 bytes (> 100 MiB)
        using var compressed = new MemoryStream();

        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            var chunk = new byte[2000];
            for (var i = 0; i < 1000; i++)
            {
                chunk[i * 2] = 0x81;
                chunk[(i * 2) + 1] = (byte)' ';
            }

            for (var written = 0; written < pairs; written += 1000)
            {
                zlib.Write(chunk);
            }

            zlib.WriteByte(128); // EOD
        }

        await using var pdf = _PdfWithPage(compressed.ToArray(), "[/FlateDecode /RunLengthDecode]");
        pdf.Length.Should().BeLessThan(64 * 1024);

        // when
        var act = async () => await _sut.GetTextAsync(pdf, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*RunLength*");
    }

    [Fact]
    public async Task should_refuse_a_ccitt_fax_stream_that_requests_an_oversized_bitmap()
    {
        // given: a tiny PDF whose CCITTFax stream declares 1,000,000 columns x 900 rows (~107 MiB > 100 MiB limit)
        await using var pdf = _PdfWithPage(
            [0x00, 0x01],
            "/CCITTFaxDecode /DecodeParms << /Columns 1000000 /Rows 900 >>"
        );

        // when
        var act = async () => await _sut.GetTextAsync(pdf, cancellationToken: AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidDataException>().WithMessage("*CCITTFax*");
    }

    [Fact]
    public async Task should_throw_operation_canceled_immediately_on_seekable_pdf_when_token_is_cancelled()
    {
        // given: a valid 0-page seekable PDF and an already-cancelled token
        await using var pdf = _PdfWithZeroPages();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = async () => await _sut.GetTextAsync(pdf, cancellationToken: cts.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static MemoryStream _PdfWithZeroPages()
    {
        var pdf = new MemoryStream();
        var offsets = new List<long>();

        void write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));

        void writeObject(string body)
        {
            offsets.Add(pdf.Position);
            write($"{offsets.Count} 0 obj\n{body}\nendobj\n");
        }

        write("%PDF-1.7\n");
        writeObject("<< /Type /Catalog /Pages 2 0 R >>");
        writeObject("<< /Type /Pages /Kids [] /Count 0 >>");

        var xref = pdf.Position;
        var table = new StringBuilder();
        table.Append(CultureInfo.InvariantCulture, $"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");

        foreach (var offset in offsets)
        {
            table.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        table.Append(
            CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"
        );
        write(table.ToString());
        pdf.Position = 0;

        return pdf;
    }

    /// <summary>
    /// Builds a one-page PDF whose content stream is the zlib data <paramref name="writeContent"/> writes, using a
    /// standard font so no font program is embedded.
    /// </summary>
    private static MemoryStream _PdfWithFlatePage(Action<ZLibStream> writeContent)
    {
        using var compressed = new MemoryStream();

        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            writeContent(zlib);
        }

        return _PdfWithPage(compressed.ToArray(), "/FlateDecode");
    }

    /// <summary>
    /// Builds a one-page PDF whose content stream is <paramref name="encoded"/> under <paramref name="filter"/>, using
    /// a standard font so no font program is embedded.
    /// </summary>
    private static MemoryStream _PdfWithPage(byte[] encoded, string filter)
    {
        var pdf = new MemoryStream();
        var offsets = new List<long>();

        void write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));

        void writeObject(string body)
        {
            offsets.Add(pdf.Position);
            write($"{offsets.Count} 0 obj\n{body}\nendobj\n");
        }

        write("%PDF-1.7\n");
        writeObject("<< /Type /Catalog /Pages 2 0 R >>");
        writeObject("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        writeObject(
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R "
                + "/Resources << /Font << /F1 5 0 R >> >> >>"
        );
        offsets.Add(pdf.Position);
        write($"4 0 obj\n<< /Length {encoded.Length} /Filter {filter} >>\nstream\n");
        pdf.Write(encoded);
        write("\nendstream\nendobj\n");
        writeObject("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");

        var xref = pdf.Position;
        var table = new StringBuilder();
        table.Append(CultureInfo.InvariantCulture, $"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");

        foreach (var offset in offsets)
        {
            table.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }

        table.Append(
            CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"
        );
        write(table.ToString());
        pdf.Position = 0;

        return pdf;
    }

    /// <summary>A non-seekable stream of <paramref name="length"/> zero bytes that it never holds in memory.</summary>
    private sealed class ZeroStream(long length) : Stream
    {
        private long _remaining = length;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            var read = (int)Math.Min(buffer.Length, _remaining);
            buffer[..read].Clear();
            _remaining -= read;

            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
