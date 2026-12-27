// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IO;
using Headless.Testing.Tests;

namespace Tests.IO;

public sealed class NonSeekableStreamTests : TestBase
{
    [Fact]
    public void should_return_false_when_can_seek()
    {
        // given
        using var inner = new MemoryStream();
        using var sut = new NonSeekableStream(inner);

        // when/then
        sut.CanSeek.Should().BeFalse();
    }

    [Fact]
    public void should_throw_not_supported_exception_when_seek()
    {
        // given
        using var inner = new MemoryStream([1, 2, 3]);
        using var sut = new NonSeekableStream(inner);

        // when
        var act = () => sut.Seek(0, SeekOrigin.Begin);

        // then
        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void should_throw_not_supported_exception_when_position_set()
    {
        // given
        using var inner = new MemoryStream([1, 2, 3]);
        using var sut = new NonSeekableStream(inner);

        // when
        var act = () => sut.Position = 0;

        // then
        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void should_throw_not_supported_exception_when_length()
    {
        // given
        using var inner = new MemoryStream([1, 2, 3]);
        using var sut = new NonSeekableStream(inner);

        // when
        var act = () => _ = sut.Length;

        // then
        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void should_throw_not_supported_exception_when_set_length()
    {
        // given
        using var inner = new MemoryStream();
        using var sut = new NonSeekableStream(inner);

        // when
        var act = () => sut.SetLength(100);

        // then
        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void should_delegate_can_read_to_inner_stream()
    {
        // given
        using var inner = new MemoryStream();
        using var sut = new NonSeekableStream(inner);

        // when/then
        sut.CanRead.Should().Be(inner.CanRead);
    }

    [Fact]
    public void should_delegate_can_write_to_inner_stream()
    {
        // given
        using var inner = new MemoryStream();
        using var sut = new NonSeekableStream(inner);

        // when/then
        sut.CanWrite.Should().Be(inner.CanWrite);
    }

    [Fact]
    public void should_throw_not_supported_exception_when_position_get()
    {
        // given
        using var inner = new MemoryStream([1, 2, 3, 4, 5]);
        inner.Position = 3;
        using var sut = new NonSeekableStream(inner);

        // when - the getter must not leak the seekable inner position; CanSeek is hard-false.
        var act = () => _ = sut.Position;

        // then
        act.Should().Throw<NotSupportedException>();
    }

    [Fact]
    public void should_throw_object_disposed_exception_when_position_get_disposed()
    {
        // given
        using var inner = new MemoryStream([1, 2, 3]);
        var sut = new NonSeekableStream(inner);
        sut.Dispose();

        // when
        var act = () => _ = sut.Position;

        // then
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void should_delegate_read_to_inner_stream()
    {
        // given
        byte[] data = [10, 20, 30, 40, 50];
        using var inner = new MemoryStream(data);
        using var sut = new NonSeekableStream(inner);
        var buffer = new byte[3];

        // when
        var bytesRead = sut.Read(buffer, 0, 3);

        // then
        bytesRead.Should().Be(3);
        buffer.Should().BeEquivalentTo(new byte[] { 10, 20, 30 });
    }

    [Fact]
    public void should_delegate_write_to_inner_stream()
    {
        // given
        using var inner = new MemoryStream();
        using var sut = new NonSeekableStream(inner);
        byte[] data = [1, 2, 3];

        // when
        sut.Write(data, 0, 3);

        // then
        inner.ToArray().Should().BeEquivalentTo(data);
    }

    [Fact]
    public void should_delegate_flush_to_inner_stream()
    {
        // given
        using var store = new MemoryStream();
        using var inner = new BufferedStream(store);
        using var sut = new NonSeekableStream(inner);
        sut.WriteByte(1);
        store.Length.Should().Be(0, "the byte must still sit in the inner buffer before the flush");

        // when
        sut.Flush();

        // then
        store.Length.Should().Be(1);
    }

    [Fact]
    public void should_delegate_close_to_inner_stream()
    {
        // given
        using var inner = new MemoryStream();
        var sut = new NonSeekableStream(inner);

        // when
        sut.Close();

        // then - inner stream should be closed
        var act = () => inner.ReadByte();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void should_dispose_inner_stream_on_dispose()
    {
        // given
        using var inner = new MemoryStream();
        var sut = new NonSeekableStream(inner);

        // when
        sut.Dispose();

        // then
        var act = () => inner.ReadByte();
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void should_set_is_disposed_on_dispose()
    {
        // given
        using var inner = new MemoryStream();
        var sut = new NonSeekableStream(inner);

        // when
        sut.Dispose();

        // then
        sut.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public void should_handle_multiple_dispose_calls()
    {
        // given
        using var inner = new MemoryStream();
        var sut = new NonSeekableStream(inner);

        // when
        sut.Dispose();
        var act = () => sut.Dispose();

        // then
        act.Should().NotThrow();
    }

    [Fact]
    public void should_throw_object_disposed_exception_when_seek_disposed()
    {
        // given
        using var inner = new MemoryStream([1, 2, 3]);
        var sut = new NonSeekableStream(inner);
        sut.Dispose();

        // when
        var act = () => sut.Seek(0, SeekOrigin.Begin);

        // then
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void should_throw_object_disposed_exception_when_position_set_disposed()
    {
        // given
        using var inner = new MemoryStream([1, 2, 3]);
        var sut = new NonSeekableStream(inner);
        sut.Dispose();

        // when
        var act = () => sut.Position = 0;

        // then
        act.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_delegate_read_async_byte_array_to_inner_stream()
    {
        // given
        byte[] data = [10, 20, 30, 40, 50];
        await using var inner = new MemoryStream(data);
        await using var sut = new NonSeekableStream(inner);
        var buffer = new byte[3];

        // when
        var bytesRead = await sut.ReadAsync(buffer.AsMemory(0, 3), AbortToken);

        // then
        bytesRead.Should().Be(3);
        buffer.Should().BeEquivalentTo(new byte[] { 10, 20, 30 });
    }

    [Fact]
    public async Task should_delegate_read_async_memory_to_inner_stream()
    {
        // given
        byte[] data = [10, 20, 30, 40, 50];
        await using var inner = new MemoryStream(data);
        await using var sut = new NonSeekableStream(inner);
        var buffer = new byte[3];

        // when
        var bytesRead = await sut.ReadAsync(buffer.AsMemory(), AbortToken);

        // then
        bytesRead.Should().Be(3);
        buffer.Should().BeEquivalentTo(new byte[] { 10, 20, 30 });
    }

    [Fact]
    public void should_delegate_read_span_to_inner_stream()
    {
        // given
        byte[] data = [10, 20, 30, 40, 50];
        using var inner = new MemoryStream(data);
        using var sut = new NonSeekableStream(inner);
        var buffer = new byte[3];

        // when
        var bytesRead = sut.Read(buffer.AsSpan());

        // then
        bytesRead.Should().Be(3);
        buffer.Should().BeEquivalentTo(new byte[] { 10, 20, 30 });
    }

    [Fact]
    public void should_delegate_write_span_to_inner_stream()
    {
        // given
        using var inner = new MemoryStream();
        using var sut = new NonSeekableStream(inner);
        byte[] data = [1, 2, 3];

        // when
        sut.Write(data.AsSpan());

        // then
        inner.ToArray().Should().BeEquivalentTo(data);
    }

    [Fact]
    public async Task should_delegate_write_async_byte_array_to_inner_stream()
    {
        // given
        await using var inner = new MemoryStream();
        await using var sut = new NonSeekableStream(inner);
        byte[] data = [1, 2, 3];

        // when
        await sut.WriteAsync(data.AsMemory(0, 3), AbortToken);

        // then
        inner.ToArray().Should().BeEquivalentTo(data);
    }

    [Fact]
    public async Task should_delegate_write_async_memory_to_inner_stream()
    {
        // given
        await using var inner = new MemoryStream();
        await using var sut = new NonSeekableStream(inner);
        byte[] data = [1, 2, 3];

        // when
        await sut.WriteAsync(data.AsMemory(), AbortToken);

        // then
        inner.ToArray().Should().BeEquivalentTo(data);
    }

    [Fact]
    public async Task should_delegate_flush_async_to_inner_stream()
    {
        // given
        await using var store = new MemoryStream();
        await using var inner = new BufferedStream(store);
        await using var sut = new NonSeekableStream(inner);
        sut.WriteByte(1);
        store.Length.Should().Be(0, "the byte must still sit in the inner buffer before the flush");

        // when
        await sut.FlushAsync(AbortToken);

        // then
        store.Length.Should().Be(1);
    }

    [Fact]
    public void should_dispose_inner_stream_exactly_once_when_close()
    {
        // given
        var inner = new DisposeCountingStream();
        var sut = new NonSeekableStream(inner);

        // when - Close routes through Dispose(true); the inner stream must not be disposed twice.
        sut.Close();

        // then
        inner.DisposeCount.Should().Be(1);
    }

    [Fact]
    public void should_throw_argument_null_when_inner_stream_is_null()
    {
        // when
        var act = () => new NonSeekableStream(null!);

        // then
        act.Should().Throw<ArgumentNullException>().WithParameterName("stream");
    }

    [Fact]
    public async Task should_dispose_inner_stream_asynchronously_without_calling_sync_dispose()
    {
        // given
        var inner = new AsyncOnlyDisposeStream();
        var sut = new NonSeekableStream(inner);

        // when
        await sut.DisposeAsync();
        await sut.DisposeAsync();

        // then
        sut.IsDisposed.Should().BeTrue();
        inner.AsyncDisposeCount.Should().Be(1);
    }

    [Fact]
    public void should_forward_timeout_properties_and_apm_methods_to_inner_stream()
    {
        // given
        using var inner = new TimeoutAndApmStream();
        using var sut = new NonSeekableStream(inner);
        var buffer = new byte[4];

        // when
        sut.ReadTimeout = 1500;
        sut.WriteTimeout = 2500;
        var readResult = sut.BeginRead(buffer, 0, buffer.Length, null, null);
        var bytesRead = sut.EndRead(readResult);
        var writeResult = sut.BeginWrite(buffer, 0, buffer.Length, null, null);
        sut.EndWrite(writeResult);

        // then
        sut.CanTimeout.Should().BeTrue();
        sut.ReadTimeout.Should().Be(1500);
        sut.WriteTimeout.Should().Be(2500);
        inner.ReadTimeout.Should().Be(1500);
        inner.WriteTimeout.Should().Be(2500);
        bytesRead.Should().Be(2);
        inner.BeginReadCalled.Should().BeTrue();
        inner.EndReadCalled.Should().BeTrue();
        inner.BeginWriteCalled.Should().BeTrue();
        inner.EndWriteCalled.Should().BeTrue();
    }

    private sealed class AsyncOnlyDisposeStream : MemoryStream
    {
        public int AsyncDisposeCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                throw new InvalidOperationException("Synchronous operations are disallowed.");
            }

            base.Dispose(disposing);
        }

#pragma warning disable CA2215 // Intentionally avoids base.DisposeAsync(), which routes to sync Dispose().
        public override ValueTask DisposeAsync()
        {
            AsyncDisposeCount++;
            GC.SuppressFinalize(this);
            return ValueTask.CompletedTask;
        }
#pragma warning restore CA2215
    }

    private sealed class TimeoutAndApmStream : MemoryStream
    {
        public override bool CanTimeout => true;
        public override int ReadTimeout { get; set; }
        public override int WriteTimeout { get; set; }
        public bool BeginReadCalled { get; private set; }
        public bool EndReadCalled { get; private set; }
        public bool BeginWriteCalled { get; private set; }
        public bool EndWriteCalled { get; private set; }

        public override IAsyncResult BeginRead(
            byte[] buffer,
            int offset,
            int count,
            AsyncCallback? callback,
            object? state
        )
        {
            BeginReadCalled = true;
            return Task.FromResult(2);
        }

        public override int EndRead(IAsyncResult asyncResult)
        {
            EndReadCalled = true;
            return ((Task<int>)asyncResult).Result;
        }

        public override IAsyncResult BeginWrite(
            byte[] buffer,
            int offset,
            int count,
            AsyncCallback? callback,
            object? state
        )
        {
            BeginWriteCalled = true;
            return Task.CompletedTask;
        }

        public override void EndWrite(IAsyncResult asyncResult)
        {
            EndWriteCalled = true;
        }
    }

    private sealed class DisposeCountingStream : MemoryStream
    {
        public int DisposeCount { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
            }

            base.Dispose(disposing);
        }
    }
}
