// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.Serializer;

namespace Tests;

public sealed class PooledByteBufferWriterTests
{
    [Fact]
    public void should_preserve_written_bytes_when_buffer_grows()
    {
        // given
        using var writer = new PooledByteBufferWriter();
        var first = Enumerable.Range(0, 256).Select(static value => (byte)value).ToArray();
        var second = Enumerable.Range(0, 300).Select(static value => (byte)(value % 251)).ToArray();

        writer.Write(first);

        // when
        writer.Write(second);

        // then
        writer.WrittenSpan.ToArray().Should().Equal([.. first, .. second]);
        writer.WrittenMemory.ToArray().Should().Equal([.. first, .. second]);
    }

    [Fact]
    public void should_reject_negative_advance_without_changing_written_length()
    {
        // given
        using var writer = new PooledByteBufferWriter();

        // when
        var act = () => writer.Advance(-1);

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("Cannot advance past the end of the buffer.");
        writer.WrittenSpan.ToArray().Should().BeEmpty();
    }

    [Fact]
    public void should_reject_advance_beyond_granted_buffer_without_changing_written_length()
    {
        // given
        using var writer = new PooledByteBufferWriter();
        var grantedLength = writer.GetSpan().Length;

        // when
        var act = () => writer.Advance(grantedLength + 1);

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("Cannot advance past the end of the buffer.");
        writer.WrittenSpan.ToArray().Should().BeEmpty();
    }

    [Fact]
    public void should_throw_out_of_memory_when_size_hint_overflows_buffer_capacity()
    {
        // given
        using var writer = new PooledByteBufferWriter();

        // when
        var getSpan = () => _ = writer.GetSpan(int.MaxValue).Length;
        var getMemory = () => _ = writer.GetMemory(int.MaxValue).Length;

        // then
        getSpan.Should().Throw<OutOfMemoryException>();
        getMemory.Should().Throw<OutOfMemoryException>();
    }

    [Fact]
    public void should_throw_out_of_memory_when_written_plus_size_hint_exceeds_max_array_length()
    {
        // given
        using var writer = new PooledByteBufferWriter();
        writer.Write("hello"u8);

        // when
        var getSpan = () => _ = writer.GetSpan(Array.MaxLength).Length;
        var getMemory = () => _ = writer.GetMemory(Array.MaxLength).Length;

        // then
        getSpan.Should().Throw<OutOfMemoryException>();
        getMemory.Should().Throw<OutOfMemoryException>();
    }

    [Fact]
    public void should_reject_negative_size_hint_while_allowing_zero()
    {
        // given
        using var writer = new PooledByteBufferWriter();

        // when
        var getSpan = () => _ = writer.GetSpan(-1).Length;
        var getMemory = () => _ = writer.GetMemory(-1).Length;

        // then
        getSpan.Should().Throw<ArgumentOutOfRangeException>();
        getMemory.Should().Throw<ArgumentOutOfRangeException>();
        writer.GetSpan(0).Length.Should().BePositive();
        writer.GetMemory(0).Length.Should().BePositive();
    }

    [Fact]
    public void should_throw_object_disposed_when_used_after_dispose()
    {
        // given
        var writer = new PooledByteBufferWriter();
        writer.Write("hello"u8);
        writer.Dispose();

        // when
        var readSpan = () => _ = writer.WrittenSpan.Length;
        var readMemory = () => _ = writer.WrittenMemory.Length;
        var advance = () => writer.Advance(0);
        var getSpan = () => _ = writer.GetSpan().Length;
        var getMemory = () => _ = writer.GetMemory().Length;

        // then
        readSpan.Should().Throw<ObjectDisposedException>();
        readMemory.Should().Throw<ObjectDisposedException>();
        advance.Should().Throw<ObjectDisposedException>();
        getSpan.Should().Throw<ObjectDisposedException>();
        getMemory.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void should_allow_calling_dispose_multiple_times()
    {
        // given
        var writer = new PooledByteBufferWriter();
        writer.Write("hello"u8);
        writer.Dispose();

        // when
        var act = () => writer.Dispose();

        // then
        act.Should().NotThrow();
    }
}
