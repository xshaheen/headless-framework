// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.IO;
using Headless.Testing.Tests;

namespace Tests.IO;

public sealed class StreamExtensionsTests : TestBase
{
    #region Get All Text

    [Fact]
    public void should_return_correct_text()
    {
        // given
        const string text = "Hello, World!";
        var bytes = Encoding.UTF8.GetBytes(text);
        using var stream = new MemoryStream(bytes);
        stream.Position = 5; // Mid-stream on purpose: the helper must read from the start wherever the stream is

        // when
        var result = stream.GetAllText();

        // then
        result.Should().Be(text);
        stream.Position.Should().Be(text.Length);
    }

    [Fact]
    public async Task should_return_correct_text_async()
    {
        // given
        const string text = "Hello, World!";
        var bytes = Encoding.UTF8.GetBytes(text);
        await using var stream = new MemoryStream(bytes);
        stream.Position = 5; // Mid-stream on purpose: the helper must read from the start wherever the stream is

        // when
        var result = await stream.GetAllTextAsync(AbortToken);

        // then
        result.Should().Be(text);
        stream.Position.Should().Be(text.Length);
    }

    [Fact]
    public void should_read_and_write_text_with_the_given_encoding()
    {
        // given
        const string text = "مرحبا";
        using var source = new MemoryStream(Encoding.Unicode.GetBytes(text));
        using var destination = new MemoryStream();

        // when
        var read = source.GetAllText(Encoding.Unicode);
        destination.WriteText(text, Encoding.Unicode);

        // then
        read.Should().Be(text);
        destination.ToArray().Should().Equal([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(text)]);
    }

    #endregion

    #region Get All Bytes

    [Fact]
    public void should_return_correct_bytes()
    {
        // given
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7, 8];
        using var stream = new MemoryStream(bytes);
        stream.Position = 5; // Mid-stream on purpose: the helper must read from the start wherever the stream is

        // when
        var result = stream.GetAllBytes();

        // then
        result.Should().BeEquivalentTo(bytes);
    }

    [Fact]
    public async Task should_return_correct_bytes_async()
    {
        // given
        const string text = "Hello, World!";
        var bytes = Encoding.UTF8.GetBytes(text);
        await using var stream = new MemoryStream(bytes);
        stream.Position = 5; // Mid-stream on purpose: the helper must read from the start wherever the stream is

        // when
        var result = await stream.GetAllBytesAsync(AbortToken);

        // then
        result.Should().BeEquivalentTo(bytes);
    }

    [Fact]
    public async Task should_return_all_bytes_of_an_advanced_stream_that_is_not_a_memory_stream()
    {
        // given
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7, 8];
        await using var source = new MemoryStream(bytes);
        await using var stream = source.ReadSlice(bytes.Length);

        // when
        stream.Position = 5;
        var result = stream.GetAllBytes();
        stream.Position = 5;
        var asyncResult = await stream.GetAllBytesAsync(AbortToken);

        // then
        result.Should().Equal(bytes);
        asyncResult.Should().Equal(bytes);
    }

    #endregion

    #region Write Text

    [Fact]
    public void should_write_text_to_stream()
    {
        // given
        const string text = "Hello, World!";
        using var stream = new MemoryStream();

        // when
        stream.WriteText(text);

        // then
        var resultText = stream.GetAllText();
        resultText.Should().Be(text);
        stream.Position.Should().Be(Encoding.UTF8.GetByteCount(text));
    }

    [Fact]
    public async Task should_write_text_to_stream_async()
    {
        // given
        const string text = "Hello, World!";
        await using var stream = new MemoryStream();

        // when
        await stream.WriteTextAsync(text, AbortToken);

        // then
        var resultText = await stream.GetAllTextAsync(AbortToken);
        resultText.Should().Be(text);
        stream.Position.Should().Be(Encoding.UTF8.GetByteCount(text));
    }

    [Fact]
    public async Task should_leave_the_stream_empty_when_write_text_is_canceled_before_it_starts()
    {
        // given
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await using var stream = new MemoryStream();

        // when
        var act = async () => await stream.WriteTextAsync("text", Encoding.UTF8, cts.Token);

        // then - not even the byte order mark reaches the stream
        await act.Should().ThrowAsync<OperationCanceledException>();
        stream.Length.Should().Be(0);
    }

    #endregion

    #region Create Memory Stream

    [Fact]
    public void should_create_memory_stream()
    {
        // given
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7, 8];
        using var stream = new MemoryStream(bytes);
        stream.Position = 5; // Mid-stream on purpose: the helper must read from the start wherever the stream is

        // when
        using var memoryStream = stream.CreateMemoryStream();

        // then
        memoryStream.Should().NotBeNull();
        memoryStream.Position.Should().Be(bytes.Length);
        memoryStream.Length.Should().Be(stream.Length);
        memoryStream.ToArray().Should().BeEquivalentTo(bytes);

        // then original stream is not changed
        stream.Position.Should().Be(bytes.Length);
        stream.Length.Should().Be(bytes.Length);
        stream.ToArray().Should().BeEquivalentTo(bytes);
    }

    [Fact]
    public async Task should_create_memory_stream_async()
    {
        // given
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7, 8];
        await using var stream = new MemoryStream(bytes);
        stream.Position = 5; // Mid-stream on purpose: the helper must read from the start wherever the stream is

        // when
        await using var memoryStream = await stream.CreateMemoryStreamAsync(AbortToken);

        // then
        memoryStream.Should().NotBeNull();
        memoryStream.Position.Should().Be(bytes.Length);
        memoryStream.Length.Should().Be(stream.Length);
        memoryStream.ToArray().Should().BeEquivalentTo(bytes);

        // then original stream is not changed
        stream.Position.Should().Be(bytes.Length);
        stream.Length.Should().Be(bytes.Length);
        stream.ToArray().Should().BeEquivalentTo(bytes);
    }

    [Fact]
    public async Task should_create_memory_stream_from_a_stream_that_cannot_seek()
    {
        // given
        byte[] bytes = [1, 2, 3];
        await using var first = new NonSeekableStream(new MemoryStream(bytes));
        await using var second = new NonSeekableStream(new MemoryStream(bytes));

        // when
        using var copy = first.CreateMemoryStream();
        await using var asyncCopy = await second.CreateMemoryStreamAsync(AbortToken);

        // then
        copy.ToArray().Should().Equal(bytes);
        asyncCopy.ToArray().Should().Equal(bytes);
    }

    #endregion
}
