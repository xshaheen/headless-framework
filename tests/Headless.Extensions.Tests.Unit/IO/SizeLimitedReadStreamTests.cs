// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IO;
using Headless.Testing.Tests;

namespace Tests.IO;

public sealed class SizeLimitedReadStreamTests : TestBase
{
    [Fact]
    public void should_reject_null_unreadable_and_negative_inputs()
    {
        var nullStream = () => new SizeLimitedReadStream(null!, 1);
        using var unreadableStream = new MemoryStream();
        unreadableStream.Dispose();
        var unreadable = () => new SizeLimitedReadStream(unreadableStream, 1);
        var negativeLimit = () => new SizeLimitedReadStream(Stream.Null, -1);

        nullStream.Should().Throw<ArgumentNullException>();
        unreadable.Should().Throw<ArgumentException>();
        negativeLimit.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task should_allow_content_at_the_byte_limit()
    {
        await using var source = new MemoryStream(new byte[16]);
        await using var sut = new SizeLimitedReadStream(source, 16, leaveOpen: true);

        await sut.CopyToAsync(Stream.Null, AbortToken);

        sut.BytesRead.Should().Be(16);
        sut.MaximumBytes.Should().Be(16);
    }

    [Fact]
    public async Task should_throw_when_async_content_exceeds_the_byte_limit()
    {
        await using var source = new MemoryStream(new byte[17]);
        await using var sut = new SizeLimitedReadStream(source, 16, leaveOpen: true);

        var act = async () => await sut.CopyToAsync(Stream.Null, AbortToken);

        var exception = await act.Should().ThrowAsync<StreamSizeLimitExceededException>();
        exception.Which.MaximumBytes.Should().Be(16);
        exception.Which.BytesRead.Should().Be(17);
    }

    [Fact]
    public void should_throw_when_sync_content_exceeds_the_byte_limit()
    {
        using var source = new MemoryStream(new byte[5]);
        using var sut = new SizeLimitedReadStream(source, 4, leaveOpen: true);
        var buffer = new byte[10];

        var act = () => sut.Read(buffer);

        act.Should().Throw<StreamSizeLimitExceededException>();
        source.Position.Should().Be(5);
    }

    [Fact]
    public void should_probe_at_most_one_byte_beyond_the_limit()
    {
        using var source = new MemoryStream(new byte[100]);
        using var sut = new SizeLimitedReadStream(source, 4, leaveOpen: true);
        var buffer = new byte[100];

        var act = () => sut.Read(buffer);

        act.Should().Throw<StreamSizeLimitExceededException>();
        source.Position.Should().Be(5);
        sut.BytesRead.Should().Be(5);
    }

    [Fact]
    public void should_rethrow_without_reading_again_after_limit_is_exceeded()
    {
        using var source = new MemoryStream(new byte[10]);
        using var sut = new SizeLimitedReadStream(source, 2, leaveOpen: true);
        var buffer = new byte[10];

        var first = () => sut.Read(buffer);
        first.Should().Throw<StreamSizeLimitExceededException>();
        var positionAfterOverflow = source.Position;

        var second = () => sut.Read(buffer);

        second.Should().Throw<StreamSizeLimitExceededException>();
        source.Position.Should().Be(positionAfterOverflow);
    }

    [Fact]
    public void should_leave_inner_stream_open_when_configured()
    {
        using var source = new MemoryStream([1]);
        var sut = new SizeLimitedReadStream(source, 1, leaveOpen: true);

        sut.Dispose();

        source.ReadByte().Should().Be(1);
    }

    [Fact]
    public void should_dispose_inner_stream_by_default()
    {
        var source = new MemoryStream([1]);
        var sut = new SizeLimitedReadStream(source, 1);

        sut.Dispose();

        var act = () => source.ReadByte();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void should_dispose_inner_stream_once_when_disposed_twice()
    {
        var source = new DisposeTrackingStream();
        var sut = new SizeLimitedReadStream(source, 1);

        sut.Dispose();
        sut.Dispose();

        source.DisposeCount.Should().Be(1);
        sut.IsDisposed.Should().BeTrue();
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task should_dispose_inner_stream_asynchronously_once_unless_left_open(bool leaveOpen, int expected)
    {
        await using var source = new DisposeTrackingStream();
        var sut = new SizeLimitedReadStream(source, 1, leaveOpen);

        await sut.DisposeAsync();
        await sut.DisposeAsync();

        source.AsyncDisposeCount.Should().Be(expected);
        source.DisposeCount.Should().Be(expected);
        sut.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public async Task should_refuse_reads_after_dispose_when_the_inner_stream_stays_open()
    {
        await using var source = new MemoryStream([1, 2]);
        var sut = new SizeLimitedReadStream(source, 2, leaveOpen: true);
        sut.CanRead.Should().BeTrue();

        await sut.DisposeAsync();

        var read = () => sut.Read(new byte[1].AsSpan());
        var readAsync = async () => await sut.ReadAsync(new byte[1].AsMemory(), AbortToken);
        sut.CanRead.Should().BeFalse();
        read.Should().Throw<ObjectDisposedException>();
        await readAsync.Should().ThrowAsync<ObjectDisposedException>();
        source.Position.Should().Be(0);
    }

    [Fact]
    public void should_count_earlier_reads_against_the_limit()
    {
        using var source = new MemoryStream(new byte[10]);
        using var sut = new SizeLimitedReadStream(source, 4, leaveOpen: true);
        sut.Read(new byte[2]).Should().Be(2);

        var act = () => sut.Read(new byte[10]);

        act.Should().Throw<StreamSizeLimitExceededException>();
        source.Position.Should().Be(5, "only one byte past the limit is needed to detect the overflow");
    }

    [Fact]
    public void should_fill_a_buffer_that_matches_the_remaining_allowance()
    {
        using var source = new MemoryStream(new byte[10]);
        using var sut = new SizeLimitedReadStream(source, 4, leaveOpen: true);

        sut.Read(new byte[4]).Should().Be(4);

        sut.BytesRead.Should().Be(4);
    }

    private sealed class DisposeTrackingStream : MemoryStream
    {
        public int DisposeCount { get; private set; }

        public int AsyncDisposeCount { get; private set; }

        public override ValueTask DisposeAsync()
        {
            AsyncDisposeCount++;

            return base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            DisposeCount++;
            base.Dispose(disposing);
        }
    }
}
