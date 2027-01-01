// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Text;
using Headless.IO;

namespace Headless.Tabular.Guards;

/// <summary>
/// Enforces strict text decoding for CSV streams: accepts UTF-8 (with or without BOM) and UTF-16 with BOM using
/// throwing decoders, or an explicitly supplied <see cref="Encoding" /> / code page, and never guesses legacy code
/// pages. Also refuses legacy binary <c>.xls</c> (OLE2) magic bytes early.
/// </summary>
internal static class TabularEncodingGuard
{
    // OLE2 Compound Document magic (legacy .xls)
    private static ReadOnlySpan<byte> Ole2Magic => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public static ValueTask<PreparedCsvInput> PrepareAsync(
        Stream source,
        TabularReadOptions options,
        long maxBytes,
        CancellationToken cancellationToken
    ) => _PrepareAsync(source, options, maxBytes, leaveEncoded: false, cancellationToken);

    /// <summary>
    /// Runs the same checks on the head of <paramref name="source" /> but returns the bytes after the byte order mark
    /// unchecked, for a caller that decodes them with <see cref="PreparedCsvInput.Encoding" /> itself.
    /// </summary>
    public static ValueTask<PreparedCsvInput> PrepareEncodedAsync(
        Stream source,
        TabularReadOptions options,
        long maxBytes,
        CancellationToken cancellationToken
    ) => _PrepareAsync(source, options, maxBytes, leaveEncoded: true, cancellationToken);

    private static async ValueTask<PreparedCsvInput> _PrepareAsync(
        Stream source,
        TabularReadOptions options,
        long maxBytes,
        bool leaveEncoded,
        CancellationToken cancellationToken
    )
    {
        if (source.CanSeek && source.Length > maxBytes)
        {
            throw new TabularException(TabularErrors.TabularByteLimitExceeded(maxBytes));
        }

#pragma warning disable CA2000 // False positive: ownership of returned stream/reader transfers to PreparedCsvInput, and failure paths dispose intermediate streams.
        SizeLimitedReadStream? limited = new(source, maxBytes, leaveOpen: true);

        // Peek up to 8 bytes to detect BOMs and reject binary legacy .xls headers.
        var preamble = new byte[8];
        var peeked = 0;
        try
        {
            while (peeked < preamble.Length)
            {
                var read = await limited
                    .ReadAsync(preamble.AsMemory(peeked, preamble.Length - peeked), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                peeked += read;
            }

            if (peeked >= Ole2Magic.Length && preamble.AsSpan(0, Ole2Magic.Length).SequenceEqual(Ole2Magic))
            {
                throw new TabularException(TabularErrors.TabularUnsupportedFormat("xls"));
            }

            var (encoding, bomLength, isUtf8FastPath) = _ResolveEncoding(options, preamble.AsSpan(0, peeked));
            PrefixedReadStream? replay = new(limited, preamble, bomLength, peeked - bomLength, maxBytes);
            limited = null; // Ownership transferred to replay.

            try
            {
                if (leaveEncoded)
                {
                    var encoded = replay;
                    replay = null; // Ownership transferred to the returned input.
                    return new PreparedCsvInput(encoded, textReader: null, encoding, bomLength > 0);
                }

                if (isUtf8FastPath)
                {
                    var validating = new StrictUtf8ReadStream(replay);
                    replay = null; // Ownership transferred to validating.
                    return new PreparedCsvInput(validating, textReader: null, encoding, bomLength > 0);
                }

                var reader = new StreamReader(
                    replay,
                    encoding,
                    detectEncodingFromByteOrderMarks: false,
                    bufferSize: 16_384,
                    leaveOpen: false
                );
                replay = null; // Ownership transferred to reader.
                return new PreparedCsvInput(stream: null, reader, encoding, bomLength > 0);
            }
            finally
            {
                if (replay is not null)
                {
                    await replay.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        catch (StreamSizeLimitExceededException ex)
        {
            throw new TabularException(TabularErrors.TabularByteLimitExceeded(maxBytes), ex);
        }
        finally
        {
            if (limited is not null)
            {
                await limited.DisposeAsync().ConfigureAwait(false);
            }
        }
#pragma warning restore CA2000
    }

    private static (Encoding Encoding, int BomLength, bool IsUtf8FastPath) _ResolveEncoding(
        TabularReadOptions options,
        ReadOnlySpan<byte> head
    )
    {
        if (options.Encoding is not null)
        {
            var strict = _MakeStrict(options.Encoding);
            var bom = _MatchBomLength(strict, head);
            var isUtf8 = strict.CodePage == Encoding.UTF8.CodePage;
            return (strict, bom, isUtf8);
        }

        if (options.CodePage is { } codePage)
        {
            Encoding resolved;
            try
            {
                resolved = Encoding.GetEncoding(
                    codePage,
                    EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback
                );
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                throw new TabularException(
                    TabularErrors.TabularUnsupportedEncoding(codePage.ToString(CultureInfo.InvariantCulture)),
                    ex
                );
            }

            var bom = _MatchBomLength(resolved, head);
            var isUtf8 = resolved.CodePage == Encoding.UTF8.CodePage;
            return (resolved, bom, isUtf8);
        }

        // Default policy: accept UTF-8 (with or without BOM) and UTF-16 (LE/BE) with BOM, decoded strictly.
        if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
        {
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), 3, true);
        }

        if (head.Length >= 2 && head[0] == 0xFF && head[1] == 0xFE)
        {
            return (new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true), 2, false);
        }

        if (head.Length >= 2 && head[0] == 0xFE && head[1] == 0xFF)
        {
            return (new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true), 2, false);
        }

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true), 0, true);
    }

    private static Encoding _MakeStrict(Encoding encoding)
    {
        if (encoding.DecoderFallback is DecoderExceptionFallback)
        {
            return encoding;
        }

        var clone = (Encoding)encoding.Clone();
        clone.DecoderFallback = DecoderFallback.ExceptionFallback;
        return clone;
    }

    private static int _MatchBomLength(Encoding encoding, ReadOnlySpan<byte> head)
    {
        // Match the canonical BOM for Unicode code pages even when the caller supplied a no-preamble Encoding instance.
        ReadOnlySpan<byte> preamble = encoding.CodePage switch
        {
            65001 => [0xEF, 0xBB, 0xBF],
            1200 => [0xFF, 0xFE],
            1201 => [0xFE, 0xFF],
            12000 => [0xFF, 0xFE, 0x00, 0x00],
            12001 => [0x00, 0x00, 0xFE, 0xFF],
            _ => encoding.GetPreamble(),
        };

        if (preamble.Length > 0 && head.Length >= preamble.Length && head[..preamble.Length].SequenceEqual(preamble))
        {
            return preamble.Length;
        }

        return 0;
    }
}

internal sealed class PreparedCsvInput(Stream? stream, TextReader? textReader, Encoding encoding, bool hasByteOrderMark)
    : IAsyncDisposable
{
    public Stream? Stream { get; } = stream;

    public TextReader? TextReader { get; } = textReader;

    public Encoding Encoding { get; } = encoding;

    public bool HasByteOrderMark { get; } = hasByteOrderMark;

    public async ValueTask DisposeAsync()
    {
        if (TextReader is not null)
        {
            TextReader.Dispose();
        }
        else if (Stream is not null)
        {
            await Stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Replays already-peeked header bytes ahead of the remaining inner stream and translates byte-limit violations into
/// coded <see cref="TabularException" /> errors for both UTF-8 and non-UTF-8 readers.
/// </summary>
#pragma warning disable CA1065 // Stream requires unsupported Length/Position properties on a forward-only stream.
internal sealed class PrefixedReadStream(Stream inner, byte[] prefix, int offset, int count, long maxBytes) : Stream
{
    private int _offset = offset;
    private int _remaining = count;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_remaining > 0)
        {
            var toCopy = Math.Min(_remaining, buffer.Length);
            prefix.AsSpan(_offset, toCopy).CopyTo(buffer);
            _offset += toCopy;
            _remaining -= toCopy;
            return toCopy;
        }

        try
        {
            return inner.Read(buffer);
        }
        catch (StreamSizeLimitExceededException ex)
        {
            throw new TabularException(TabularErrors.TabularByteLimitExceeded(maxBytes), ex);
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_remaining > 0)
        {
            var toCopy = Math.Min(_remaining, buffer.Length);
            prefix.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            _remaining -= toCopy;
            return ValueTask.FromResult(toCopy);
        }

        return _ReadInnerAsync(buffer, cancellationToken);
    }

    private async ValueTask<int> _ReadInnerAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        try
        {
            return await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (StreamSizeLimitExceededException ex)
        {
            throw new TabularException(TabularErrors.TabularByteLimitExceeded(maxBytes), ex);
        }
    }

    public override void Flush() => throw new NotSupportedException();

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

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Validates every UTF-8 byte sequence across chunk boundaries as CsvHelper streams raw bytes, translating invalid
/// sequences into coded <see cref="TabularException" /> errors.
/// </summary>
internal sealed class StrictUtf8ReadStream(Stream inner) : Stream
{
    private readonly Decoder _decoder = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    ).GetDecoder();
    private bool _eofValidated;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            return 0;
        }

        var read = inner.Read(buffer);
        _ValidateChunk(buffer[..read], isFinal: read == 0);
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty)
        {
            return ValueTask.FromResult(0);
        }

        return _ReadAsyncCore(buffer, cancellationToken);
    }

    private async ValueTask<int> _ReadAsyncCore(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _ValidateChunk(buffer.Span[..read], isFinal: read == 0);
        return read;
    }

    private void _ValidateChunk(ReadOnlySpan<byte> bytes, bool isFinal)
    {
        if (isFinal && _eofValidated)
        {
            return;
        }

        if (isFinal)
        {
            _eofValidated = true;
        }

        if (bytes.IsEmpty && !isFinal)
        {
            return;
        }

        try
        {
            var rented = ArrayPool<char>.Shared.Rent(Math.Max(16, bytes.Length + 4));
            try
            {
                var remaining = bytes;
                var flush = isFinal;
                while (true)
                {
                    _decoder.Convert(remaining, rented, flush, out var bytesUsed, out _, out var completed);
                    remaining = remaining[bytesUsed..];
                    if (completed && remaining.IsEmpty)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
        catch (DecoderFallbackException ex)
        {
            throw new TabularException(TabularErrors.TabularInvalidEncoding(), ex);
        }
    }

    public override void Flush() => throw new NotSupportedException();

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

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
#pragma warning restore CA1065
