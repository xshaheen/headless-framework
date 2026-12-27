using System.Buffers;
using Headless.IO;
using Headless.Testing.Tests;

namespace Tests.IO;

public sealed class ReadOnlySequenceStreamTests : TestBase
{
    private static readonly ReadOnlySequence<byte> _DefaultSequence = ReadOnlySequence<byte>.Empty;
    private static readonly ReadOnlySequence<byte> _SimpleSequence = new([1, 2, 3]);
    private static readonly ReadOnlySequence<byte> _MultiBlockSequence = _CreateMultiBlockSequence();
    private readonly Stream _defaultStream = _DefaultSequence.ToStream();

    protected override async ValueTask DisposeAsyncCore()
    {
        await _defaultStream.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public void read_empty_sequence()
    {
        _defaultStream.Read(new byte[1], 0, 1).Should().Be(0);
    }

    [Fact]
    public void length()
    {
        _defaultStream.Length.Should().Be(0);
        _defaultStream.Dispose();
        var act = () => _ = _defaultStream.Length;
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void set_length()
    {
        var act = () => _defaultStream.SetLength(0);
        act.Should().Throw<NotSupportedException>();
        _defaultStream.Dispose();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void can_seek()
    {
        _defaultStream.CanSeek.Should().BeTrue();
        _defaultStream.Dispose();
        _defaultStream.CanSeek.Should().BeFalse();
    }

    [Fact]
    public void can_read()
    {
        _defaultStream.CanRead.Should().BeTrue();
        _defaultStream.Dispose();
        _defaultStream.CanRead.Should().BeFalse();
    }

    [Fact]
    public void can_write()
    {
        _defaultStream.CanWrite.Should().BeFalse();
        _defaultStream.Dispose();
        _defaultStream.CanWrite.Should().BeFalse();
    }

    [Fact]
    public void can_timeout()
    {
        _defaultStream.CanTimeout.Should().BeFalse();
        _defaultStream.Dispose();
        _defaultStream.CanTimeout.Should().BeFalse();
    }

    [Fact]
    public void position()
    {
        _defaultStream.Position.Should().Be(0);
        var act = () => _defaultStream.Position = 1;
        act.Should().Throw<ArgumentOutOfRangeException>();

        var simpleStream = _SimpleSequence.ToStream();
        simpleStream.Position.Should().Be(0);
        simpleStream.Position++;
        simpleStream.Position.Should().Be(1);

        var multiBlockStream = _MultiBlockSequence.ToStream();
        (multiBlockStream.Position = 0).Should().Be(0);

        // ReadByte advances past the pre-read position, so the expected value must be captured first.
        var expected = (int)multiBlockStream.Position + 1;
        multiBlockStream.ReadByte().Should().Be(expected);

        (multiBlockStream.Position = 4).Should().Be(4);
        expected = (int)multiBlockStream.Position + 1;
        multiBlockStream.ReadByte().Should().Be(expected);

        (multiBlockStream.Position = 5).Should().Be(5);
        expected = (int)multiBlockStream.Position + 1;
        multiBlockStream.ReadByte().Should().Be(expected);

        (multiBlockStream.Position = 0).Should().Be(0);
        expected = (int)multiBlockStream.Position + 1;
        multiBlockStream.ReadByte().Should().Be(expected);

        (multiBlockStream.Position = 9).Should().Be(9);
        multiBlockStream.ReadByte().Should().Be(-1);

        var actTooHigh = () => multiBlockStream.Position = 10;
        actTooHigh.Should().Throw<ArgumentOutOfRangeException>();
        var actNegative = () => multiBlockStream.Position = -1;
        actNegative.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void flush()
    {
        var act = () => _defaultStream.Flush();
        act.Should().Throw<NotSupportedException>();
        _defaultStream.Dispose();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task flush_async()
    {
        var act = () => _defaultStream.FlushAsync(AbortToken);
        await act.Should().ThrowAsync<NotSupportedException>();
        await _defaultStream.DisposeAsync();
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public void write()
    {
        var act = () => _defaultStream.Write(new byte[1], 0, 1);
        act.Should().Throw<NotSupportedException>();
        _defaultStream.Dispose();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task write_async()
    {
        var act = () => _defaultStream.WriteAsync(new byte[1], 0, 1, AbortToken);
        await act.Should().ThrowAsync<NotSupportedException>();
        await _defaultStream.DisposeAsync();
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public void write_byte()
    {
        var act = () => _defaultStream.WriteByte(1);
        act.Should().Throw<NotSupportedException>();
        _defaultStream.Dispose();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void seek_empty_stream()
    {
        var stream = _DefaultSequence.ToStream();
        stream.Seek(0, SeekOrigin.Begin).Should().Be(0);
        stream.Seek(0, SeekOrigin.Current).Should().Be(0);
        stream.Seek(0, SeekOrigin.End).Should().Be(0);
    }

    [Fact]
    public void seek()
    {
        var stream = _MultiBlockSequence.ToStream();
        stream.Seek(0, SeekOrigin.Begin).Should().Be(0);
        stream.Position.Should().Be(0);
        // ReadByte advances past the pre-read position, so the expected value must be captured first.
        var expected = (int)stream.Position + 1;
        stream.ReadByte().Should().Be(expected);

        stream.Seek(4, SeekOrigin.Begin).Should().Be(4);
        stream.Position.Should().Be(4);
        expected = (int)stream.Position + 1;
        stream.ReadByte().Should().Be(expected);

        stream.Seek(7, SeekOrigin.Begin).Should().Be(7);
        stream.Position.Should().Be(7);
        expected = (int)stream.Position + 1;
        stream.ReadByte().Should().Be(expected);

        stream.Seek(1, SeekOrigin.Current).Should().Be(9);
        stream.Position.Should().Be(9);

        stream.Seek(-8, SeekOrigin.Current).Should().Be(1);
        stream.Position.Should().Be(1);
        expected = (int)stream.Position + 1;
        stream.ReadByte().Should().Be(expected);

        stream.Seek(3, SeekOrigin.Current).Should().Be(5);
        stream.Position.Should().Be(5);
        expected = (int)stream.Position + 1;
        stream.ReadByte().Should().Be(expected);

        stream.Position = 0;
        stream.Seek(0, SeekOrigin.End).Should().Be(9);
        stream.Position.Should().Be(9);
        stream.ReadByte().Should().Be(-1);

        stream.Position = 0;
        stream.Seek(-1, SeekOrigin.End).Should().Be(8);
        stream.Position.Should().Be(8);
        expected = (int)stream.Position + 1;
        stream.ReadByte().Should().Be(expected);

        stream.Seek(-4, SeekOrigin.End).Should().Be(5);
        stream.Position.Should().Be(5);
        expected = (int)stream.Position + 1;
        stream.ReadByte().Should().Be(expected);

        var actPastEnd = () => stream.Seek(1, SeekOrigin.End);
        actPastEnd.Should().Throw<ArgumentOutOfRangeException>();
        // Seeking before the beginning now surfaces as an IOException (was ArgumentOutOfRangeException).
        var actBeforeBegin = () => stream.Seek(-1, SeekOrigin.Begin);
        actBeforeBegin.Should().Throw<IOException>();

        stream.Dispose();
        var actDisposed = () => stream.Seek(0, SeekOrigin.Begin);
        actDisposed.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void seek_before_begin_throws_io_exception()
    {
        var stream = _MultiBlockSequence.ToStream();

        // Begin with a negative offset.
        var actBegin = () => stream.Seek(-1, SeekOrigin.Begin);
        actBegin.Should().Throw<IOException>();

        // Current that underflows past the start.
        stream.Position = 2;
        var actCurrent = () => stream.Seek(-5, SeekOrigin.Current);
        actCurrent.Should().Throw<IOException>();

        // End that underflows past the start.
        var actEnd = () => stream.Seek(-(_MultiBlockSequence.Length + 1), SeekOrigin.End);
        actEnd.Should().Throw<IOException>();
    }

    [Fact]
    public void read_byte()
    {
        var stream = _MultiBlockSequence.ToStream();

        for (var i = 0; i < _MultiBlockSequence.Length; i++)
        {
            stream.ReadByte().Should().Be(i + 1);
        }

        stream.ReadByte().Should().Be(-1);
        stream.ReadByte().Should().Be(-1);
    }

    [Fact]
    public void read()
    {
        var stream = _MultiBlockSequence.ToStream();
        var buffer = new byte[_MultiBlockSequence.Length + 2];
        stream.Read(buffer, 0, 2).Should().Be(2);
        buffer.Take(3).Should().Equal([1, 2, 0]);
        stream.Position.Should().Be(2);

        stream.Read(buffer, 3, 2).Should().Be(2);
        buffer.Take(6).Should().Equal([1, 2, 0, 3, 4, 0]);

        stream.Read(buffer, 5, buffer.Length - 5).Should().Be(5);
        buffer.Should().Equal([1, 2, 0, 3, 4, 5, 6, 7, 8, 9, 0]);
        stream.Position.Should().Be(9);

        stream.Read(buffer, 0, buffer.Length).Should().Be(0);
        stream.Read(buffer, 0, buffer.Length).Should().Be(0);
        stream.Position.Should().Be(9);
    }

    [Fact]
    public void read_async_returns_synchronously()
    {
        var stream = _SimpleSequence.ToStream();
        stream.ReadAsync(new byte[1], 0, 1, AbortToken).IsCompleted.Should().BeTrue();
    }

    [Fact]
    public async Task read_async_reuses_task_result()
    {
        var stream = _MultiBlockSequence.ToStream();
        var task1 = stream.ReadAsync(new byte[1], 0, 1, AbortToken);
        var task2 = stream.ReadAsync(new byte[1], 0, 1, AbortToken);
        task2.Should().BeSameAs(task1);
        (await task1).Should().Be(1);

        var task3 = stream.ReadAsync(new byte[2], 0, 2, AbortToken);
        var task4 = stream.ReadAsync(new byte[2], 0, 2, AbortToken);
        task4.Should().BeSameAs(task3);
        (await task3).Should().Be(2);
    }

    [Fact]
    public async Task read_async_works()
    {
        var stream = _MultiBlockSequence.ToStream();
        var buffer = new byte[_MultiBlockSequence.Length + 2];
        (await stream.ReadAsync(buffer.AsMemory(0, 2), AbortToken)).Should().Be(2);
        buffer.Take(3).Should().Equal([1, 2, 0]);
        stream.Position.Should().Be(2);

        (await stream.ReadAsync(buffer.AsMemory(3, 2), AbortToken)).Should().Be(2);
        buffer.Take(6).Should().Equal([1, 2, 0, 3, 4, 0]);

        (await stream.ReadAsync(buffer.AsMemory(5, buffer.Length - 5), AbortToken)).Should().Be(5);
        buffer.Should().Equal([1, 2, 0, 3, 4, 5, 6, 7, 8, 9, 0]);
        stream.Position.Should().Be(9);

        (await stream.ReadAsync(buffer, AbortToken)).Should().Be(0);
        stream.Position.Should().Be(9);
    }

    [Fact]
    public async Task copy_to_async()
    {
        var stream = _MultiBlockSequence.ToStream();
        var ms = new MemoryStream();
        await stream.CopyToAsync(ms, AbortToken);
        ms.ToArray().Should().Equal(_MultiBlockSequence.ToArray());
    }

    [Fact]
    public async Task copy_to_async_after_partial_read_copies_only_remainder()
    {
        var stream = _MultiBlockSequence.ToStream();
        var head = new byte[3];
        (await stream.ReadAsync(head.AsMemory(0, 3), AbortToken)).Should().Be(3);
        stream.Position.Should().Be(3);

        var ms = new MemoryStream();
        await stream.CopyToAsync(ms, AbortToken);

        // Only the unread remainder is copied, and the stream is drained to the end.
        ms.ToArray().Should().Equal([4, 5, 6, 7, 8, 9]);
        stream.Position.Should().Be(_MultiBlockSequence.Length);
    }

    [Fact]
    public void is_disposed()
    {
        var stream = (DisposableReadOnlySequenceStream)_defaultStream;
        stream.IsDisposed.Should().BeFalse();
        _defaultStream.Dispose();
        stream.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public void dispose_runs_the_dispose_action_with_its_argument()
    {
        var released = new List<object?>();
        var stream = _SimpleSequence.ToStream(released.Add, "rented-buffer");
        released.Should().BeEmpty();

        stream.Dispose();

        released.Should().Equal("rented-buffer");
    }

    [Fact]
    public async Task read_async_with_a_canceled_token_consumes_nothing()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await using var stream = _MultiBlockSequence.ToStream();

#pragma warning disable CA1835 // False positive: the array overload is itself under test.
        var readArray = async () => await stream.ReadAsync(new byte[1], 0, 1, cts.Token);
#pragma warning restore CA1835
        var readMemory = async () => await stream.ReadAsync(new byte[1].AsMemory(), cts.Token);

        await readArray.Should().ThrowAsync<OperationCanceledException>();
        await readMemory.Should().ThrowAsync<OperationCanceledException>();
        stream.Position.Should().Be(0);
    }

    [Fact]
    public void read_after_dispose_throws()
    {
        var stream = _MultiBlockSequence.ToStream();
        stream.Dispose();
        var act = () => stream.Read(new byte[1], 0, 1);
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void read_span_after_dispose_throws()
    {
        var stream = _MultiBlockSequence.ToStream();
        stream.Dispose();
        var act = () => stream.Read(new byte[1].AsSpan());
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void read_byte_after_dispose_throws()
    {
        var stream = _MultiBlockSequence.ToStream();
        stream.Dispose();
        var act = () => stream.ReadByte();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task read_async_after_dispose_throws()
    {
        var stream = _MultiBlockSequence.ToStream();
        await stream.DisposeAsync();
        var act = () => stream.ReadAsync(new byte[1], 0, 1, AbortToken);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task read_async_memory_after_dispose_throws()
    {
        var stream = _MultiBlockSequence.ToStream();
        await stream.DisposeAsync();
        var act = async () => await stream.ReadAsync(new byte[1].AsMemory(), AbortToken);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public void position_get_after_dispose_throws()
    {
        var stream = _MultiBlockSequence.ToStream();
        stream.Dispose();
        var act = () => _ = stream.Position;
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void position_set_after_dispose_throws()
    {
        var stream = _MultiBlockSequence.ToStream();
        stream.Dispose();
        var act = () => stream.Position = 0;
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task copy_to_async_after_dispose_throws()
    {
        var stream = _MultiBlockSequence.ToStream();
        await stream.DisposeAsync();
        var ms = new MemoryStream();
        var act = () => stream.CopyToAsync(ms, AbortToken);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public void read_with_invalid_buffer_arguments_throws_without_advancing_position()
    {
        using var stream = _MultiBlockSequence.ToStream();

        var nullBuffer = () => stream.Read(null!, 0, 1);
        var negativeOffset = () => stream.Read(new byte[2], -1, 1);
        var negativeCount = () => stream.Read(new byte[2], 0, -1);
        var outOfBounds = () => stream.Read(new byte[2], 1, 2);

        nullBuffer.Should().Throw<ArgumentNullException>().WithParameterName("buffer");
        negativeOffset.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("offset");
        negativeCount.Should().Throw<ArgumentOutOfRangeException>().WithParameterName("count");
        outOfBounds.Should().Throw<ArgumentException>();

        stream.Position.Should().Be(0);
        stream.ReadByte().Should().Be(1);
    }

    [Fact]
    public void read_byte_skips_empty_leading_and_middle_segments()
    {
        using var stream = _CreateSequenceWithEmptySegments().ToStream();

        stream.ReadByte().Should().Be(1);
        stream.ReadByte().Should().Be(2);
        stream.ReadByte().Should().Be(3);
        stream.ReadByte().Should().Be(4);
        stream.ReadByte().Should().Be(-1);
        stream.Position.Should().Be(4);
    }

    [Fact]
    public async Task copy_to_async_advances_position_past_written_segments_when_destination_fails_midway()
    {
        await using var stream = _CreateSequenceWithEmptySegments().ToStream();
        await using var destination = new FailOnNthWriteStream(failOnWriteNumber: 2);

        var act = async () => await stream.CopyToAsync(destination, 1024, AbortToken);

        await act.Should().ThrowAsync<IOException>();
        destination.Written.Should().Equal([1, 2]);
        stream.Position.Should().Be(2);

        var remaining = new byte[4];
        var read = await stream.ReadAsync(remaining, AbortToken);
        read.Should().Be(2);
        remaining[..read].Should().Equal([3, 4]);
    }

    [Fact]
    public async Task copy_to_async_with_cancelled_token_writes_nothing_and_throws_on_empty_sequence()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await using var nonEmpty = _CreateSequenceWithEmptySegments().ToStream();
        await using var destination = new FailOnNthWriteStream(failOnWriteNumber: int.MaxValue);
        var actNonEmpty = async () => await nonEmpty.CopyToAsync(destination, 1024, cts.Token);
        await actNonEmpty.Should().ThrowAsync<OperationCanceledException>();
        destination.WriteCount.Should().Be(0);
        nonEmpty.Position.Should().Be(0);

        await using var empty = _DefaultSequence.ToStream();
        var actEmpty = async () => await empty.CopyToAsync(destination, 1024, cts.Token);
        await actEmpty.Should().ThrowAsync<OperationCanceledException>();
        destination.WriteCount.Should().Be(0);
    }

    [Fact]
    public async Task copy_to_async_validates_arguments_even_on_empty_sequence()
    {
        await using var empty = _DefaultSequence.ToStream();
        await using var destination = new MemoryStream();

        var nullDestination = async () => await empty.CopyToAsync(null!, 1024, AbortToken);
        var zeroBuffer = async () => await empty.CopyToAsync(destination, 0, AbortToken);
        var negativeBuffer = async () => await empty.CopyToAsync(destination, -1, AbortToken);

        await nullDestination.Should().ThrowAsync<ArgumentNullException>().WithParameterName("destination");
        await zeroBuffer.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("bufferSize");
        await negativeBuffer.Should().ThrowAsync<ArgumentOutOfRangeException>().WithParameterName("bufferSize");
    }

    private sealed class FailOnNthWriteStream(int failOnWriteNumber) : Stream
    {
        private readonly MemoryStream _inner = new();

        public int WriteCount { get; private set; }
        public byte[] Written => _inner.ToArray();

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++WriteCount == failOnWriteNumber)
            {
                throw new IOException("Simulated write failure.");
            }

            _inner.Write(buffer.Span);

            return ValueTask.CompletedTask;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class SeqSegment : ReadOnlySequenceSegment<byte>
    {
        public SeqSegment(byte[] buffer, SeqSegment? next)
        {
            Memory = buffer;
            Next = next;

            var current = this;

            while (next != null)
            {
                next.RunningIndex = current.RunningIndex + current.Memory.Length;
                current = next;
                next = (SeqSegment?)next.Next;
            }
        }
    }

    private static ReadOnlySequence<byte> _CreateMultiBlockSequence()
    {
        var seg3 = new SeqSegment([7, 8, 9], null);
        var seg2 = new SeqSegment([4, 5, 6], seg3);
        var seg1 = new SeqSegment([1, 2, 3], seg2);

        return new ReadOnlySequence<byte>(seg1, 0, seg3, seg3.Memory.Length);
    }

    private static ReadOnlySequence<byte> _CreateSequenceWithEmptySegments()
    {
        var seg3 = new SeqSegment([3, 4], null);
        var seg2 = new SeqSegment([], seg3);
        var seg1 = new SeqSegment([1, 2], seg2);
        var seg0 = new SeqSegment([], seg1);

        return new ReadOnlySequence<byte>(seg0, 0, seg3, seg3.Memory.Length);
    }
}
