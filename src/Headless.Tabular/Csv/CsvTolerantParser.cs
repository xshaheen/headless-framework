// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Headless.Tabular.Csv;

/// <summary>
/// Splits CSV text into records the way Python's <c>csv</c> module does with <c>strict=False</c>. Every record in the
/// text comes back, whatever its quoting, and with its source text when asked.
/// </summary>
internal sealed class CsvTolerantParser(
    StrictTextDecoder reader,
    string buffered,
    char delimiter,
    TabularLimitsOptions limits,
    bool keepRawText
) : IDisposable
{
    private const int _BufferSize = 16_384;

    private readonly SearchValues<char> _unquotedStops = SearchValues.Create([delimiter, '\r', '\n']);
    private readonly StringBuilder _fields = new();
    private readonly List<int> _fieldTextEnds = [];

    private char[] _buffer = ArrayPool<char>.Shared.Rent(Math.Max(_BufferSize, buffered.Length));
    private int _position;
    private int _length;
    private bool _prefixCopied;
    private int _fieldStart;
    private bool _isSkipped;
    private TabularException? _failure;

    private enum State
    {
        StartOfField,
        Unquoted,
        Quoted,
        QuoteInQuoted,
    }

    /// <summary>Gets the one-based number of the current record. Blank lines count.</summary>
    public int RecordNumber { get; private set; }

    /// <summary>Gets the number of fields in the current record, 0 for an empty line or a skipped record.</summary>
    public int FieldCount => _fieldTextEnds.Count;

    /// <summary>Gets where each field of the current record ends in <see cref="RawText" />.</summary>
    public List<int> FieldEnds { get; private set; } = [];

    /// <summary>Gets the source text of the current record with its line ending. Empty unless it is kept.</summary>
    public StringBuilder RawText { get; } = new();

    /// <summary>Gets whether the record holds only whitespace and no delimiter or quote.</summary>
    public bool IsWhitespace { get; private set; }

    public string GetField(int index)
    {
        var start = index == 0 ? 0 : _fieldTextEnds[index - 1];

        return _fields.ToString(start, _fieldTextEnds[index] - start);
    }

    /// <summary>Reads the next record, or returns <see langword="false" /> at the end of the text.</summary>
    /// <param name="firstRecordNumber">
    /// The first record the caller wants. An earlier one is skipped: its fields are not kept or counted against the
    /// column limit.
    /// </param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <exception cref="TabularException">The record exceeds a limit or holds a byte that is not valid text.</exception>
    public async ValueTask<bool> ReadAsync(int firstRecordNumber, CancellationToken cancellationToken)
    {
        if (_failure is not null)
        {
            // The failed record was read only in part, so what follows is not the start of a record.
            ExceptionDispatchInfo.Throw(_failure);
        }

        var recordNumber = RecordNumber + 1;
        _isSkipped = recordNumber < firstRecordNumber;

        try
        {
            return await _ReadRecordAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DecoderFallbackException ex)
        {
            _failure = new TabularException(TabularErrors.TabularInvalidEncoding(), ex, rowNumber: recordNumber);
            throw _failure;
        }
        catch (TabularException ex)
        {
            _failure = ex;
            throw;
        }
    }

    private async ValueTask<bool> _ReadRecordAsync(CancellationToken cancellationToken)
    {
        _fieldStart = 0;
        _fields.Clear();
        _fieldTextEnds.Clear();
        FieldEnds = [];
        RawText.Clear();
        IsWhitespace = true;

        if (_position >= _length && !await _FillAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        RecordNumber++;
        var state = State.StartOfField;
        var recordLength = 0;

        while (true)
        {
            if (_position >= _length && !await _FillAsync(cancellationToken).ConfigureAwait(false))
            {
                _EndField(recordLength);
                return true;
            }

            var consumed = _Scan(ref state, recordLength, out var lineEnding);
            recordLength += consumed;
            if (recordLength > limits.MaxRecordLength)
            {
                throw new TabularException(
                    TabularErrors.TabularRecordLengthExceeded(RecordNumber, limits.MaxRecordLength),
                    rowNumber: RecordNumber
                );
            }

            if (lineEnding == '\0')
            {
                continue;
            }

            if (recordLength > 0)
            {
                _EndField(recordLength);
            }

            _KeepRaw(1);
            _position++;

            if (
                lineEnding == '\r'
                && await _HasTextAfterRecordAsync(cancellationToken).ConfigureAwait(false)
                && _buffer[_position] == '\n'
            )
            {
                _KeepRaw(1);
                _position++;
            }

            return true;
        }
    }

    public void Dispose()
    {
        var buffer = _buffer;
        _buffer = [];
        _position = 0;
        _length = 0;
        if (buffer.Length > 0)
        {
            // Cleared because the text can hold personal data and the pool is shared.
            ArrayPool<char>.Shared.Return(buffer, clearArray: true);
        }
    }

    // Consumes buffered text up to a line ending that ends the record, which it leaves for the caller.
    private int _Scan(ref State state, int recordLength, out char lineEnding)
    {
        lineEnding = '\0';
        var start = _position;

        while (_position < _length)
        {
            var rest = _buffer.AsSpan(_position, _length - _position);
            var c = rest[0];

            if (state == State.Quoted)
            {
                var run = rest.IndexOf('"');
                run = run < 0 ? rest.Length : run;
                _Append(rest[..run]);
                _Consume(run);
                if (run < rest.Length)
                {
                    _Consume(1);
                    state = State.QuoteInQuoted;
                }

                continue;
            }

            if (c is '\r' or '\n')
            {
                lineEnding = c;
                break;
            }

            if (c == delimiter)
            {
                IsWhitespace = false;
                _EndField(recordLength + _position - start);
                if (FieldCount >= limits.MaxColumns)
                {
                    // The delimiter starts one more field.
                    throw new TabularException(
                        TabularErrors.TabularColumnLimitExceeded(limits.MaxColumns),
                        rowNumber: RecordNumber
                    );
                }

                _Consume(1);
                state = State.StartOfField;
                continue;
            }

            if (c == '"' && state is State.StartOfField or State.QuoteInQuoted)
            {
                IsWhitespace = false;
                if (state == State.QuoteInQuoted)
                {
                    _Append("\"");
                }

                _Consume(1);
                state = State.Quoted;
                continue;
            }

            // Text after a closing quote joins the field, and the rest of the field is read as unquoted.
            var end = rest.IndexOfAny(_unquotedStops);
            var text = end < 0 ? rest : rest[..end];
            _Append(text);
            IsWhitespace = IsWhitespace && !text.ContainsAnyExcept(" \t\v\f");
            _Consume(text.Length);
            state = State.Unquoted;
        }

        return _position - start;
    }

    private void _Append(ReadOnlySpan<char> text)
    {
        _fields.Append(text);
        if (_fields.Length - _fieldStart > limits.MaxFieldLength)
        {
            throw new TabularException(
                TabularErrors.TabularFieldLengthExceeded(RecordNumber, limits.MaxFieldLength.Value),
                rowNumber: RecordNumber
            );
        }
    }

    private void _EndField(int recordLength)
    {
        _fieldStart = _fields.Length;
        if (!_isSkipped)
        {
            _fieldTextEnds.Add(_fields.Length);
            FieldEnds.Add(recordLength);
        }
    }

    private void _Consume(int count)
    {
        _KeepRaw(count);
        _position += count;
    }

    private void _KeepRaw(int count)
    {
        if (keepRawText)
        {
            RawText.Append(_buffer, _position, count);
        }
    }

    private async ValueTask<bool> _HasTextAfterRecordAsync(CancellationToken cancellationToken)
    {
        try
        {
            return _position < _length || await _FillAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DecoderFallbackException)
        {
            // The invalid byte belongs to the next record, whose read fails on it again.
            return false;
        }
    }

    private async ValueTask<bool> _FillAsync(CancellationToken cancellationToken)
    {
        _position = 0;
        _length = 0;
        if (!_prefixCopied)
        {
            _prefixCopied = true;
            buffered.CopyTo(_buffer);
            _length = buffered.Length;
            if (_length > 0)
            {
                return true;
            }
        }

        _length = await reader.ReadAsync(_buffer.AsMemory(), cancellationToken).ConfigureAwait(false);

        return _length > 0;
    }
}
