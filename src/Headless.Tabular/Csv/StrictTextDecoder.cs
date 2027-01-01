// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;

namespace Headless.Tabular.Csv;

/// <summary>
/// Decodes a stream with an encoding that throws on invalid bytes. Unlike <see cref="StreamReader" />, it returns the
/// text before an invalid byte first and throws on the next read, so the caller knows where in the text the byte is.
/// </summary>
internal sealed class StrictTextDecoder(Stream stream, Encoding encoding)
{
    private readonly Decoder _decoder = encoding.GetDecoder();
    private readonly byte[] _bytes = new byte[16_384];
    private char[] _chars = new char[16_384];
    private int _position;
    private int _length;
    private bool _endOfStream;
    private DecoderFallbackException? _invalidBytes;

    /// <summary>Reads decoded text, or returns 0 at the end of the stream.</summary>
    /// <exception cref="DecoderFallbackException">
    /// The next bytes are invalid. Every later read throws it again.
    /// </exception>
    public async ValueTask<int> ReadAsync(Memory<char> destination, CancellationToken cancellationToken)
    {
        while (_position >= _length)
        {
            if (_invalidBytes is not null)
            {
                throw new DecoderFallbackException(_invalidBytes.Message, _invalidBytes);
            }

            if (_endOfStream)
            {
                return 0;
            }

            var read = await stream.ReadAsync(_bytes, cancellationToken).ConfigureAwait(false);
            _endOfStream = read == 0;
            _Decode(_bytes.AsSpan(0, read));
        }

        var count = Math.Min(destination.Length, _length - _position);
        _chars.AsSpan(_position, count).CopyTo(destination.Span);
        _position += count;

        return count;
    }

    private void _Decode(ReadOnlySpan<byte> bytes)
    {
        _position = 0;
        _length = 0;

        // Counting leaves the decoder unchanged, so the valid bytes can still be decoded after it fails.
        if (!_TryCount(bytes, out var charCount))
        {
            var valid = 0;
            var invalid = bytes.Length;
            while (invalid - valid > 1)
            {
                var middle = valid + ((invalid - valid) / 2);
                if (_TryCount(bytes[..middle], out _))
                {
                    valid = middle;
                }
                else
                {
                    invalid = middle;
                }
            }

            bytes = bytes[..valid];
            if (bytes.IsEmpty)
            {
                return;
            }

            charCount = _decoder.GetCharCount(bytes, flush: false);
        }

        if (_chars.Length < charCount)
        {
            _chars = new char[charCount];
        }

        _length = _decoder.GetChars(bytes, _chars, flush: _endOfStream);
    }

    private bool _TryCount(ReadOnlySpan<byte> bytes, out int charCount)
    {
        try
        {
            charCount = _decoder.GetCharCount(bytes, flush: _endOfStream);
            return true;
        }
        catch (DecoderFallbackException ex)
        {
            _invalidBytes = ex;
            charCount = 0;
            return false;
        }
    }
}
