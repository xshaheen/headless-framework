// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace Tests.Http;

public sealed class FormLimitExceededTests : TestBase
{
    [Fact]
    public void should_recognize_the_form_reader_refusing_a_form_over_its_value_count_limit()
    {
        var exception = _Capture(() =>
        {
            using var reader = new FormReader("a=1&b=2&c=3") { ValueCountLimit = 2 };
            reader.ReadForm();
        });

        FormLimitExceeded.Is(exception).Should().BeTrue();
    }

    [Fact]
    public async Task should_recognize_the_multipart_reader_refusing_a_body_over_its_length_limit()
    {
        var exception = await _CaptureAsync(async () =>
        {
            await using var body = _Stream(_Multipart("Content-Disposition: form-data; name=\"f\""));
            var reader = new MultipartReader("b", body) { BodyLengthLimit = 2 };
            var section = await reader.ReadNextSectionAsync(AbortToken);
            await section!.Body.CopyToAsync(Stream.Null, AbortToken);
        });

        FormLimitExceeded.Is(exception).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_recognize_a_malformed_header_that_echoes_limit_text_the_client_sent()
    {
        // given - the multipart reader echoes the offending header line, which the client controls
        var exception = await _CaptureAsync(async () =>
        {
            await using var body = _Stream(_Multipart("Form value count limit 1 exceeded."));
            var reader = new MultipartReader("b", body);
            await reader.ReadNextSectionAsync(AbortToken);
        });

        // then - a malformed form, not one over its limits
        FormLimitExceeded.Is(exception).Should().BeFalse();
    }

    [Fact]
    public void should_not_recognize_an_invalid_data_exception_with_another_message()
    {
        FormLimitExceeded.Is(new InvalidDataException("The archive is corrupt.")).Should().BeFalse();
    }

    [Fact]
    public void should_not_recognize_another_exception_type_or_null()
    {
        FormLimitExceeded
            .Is(new BadHttpRequestException("Form value count limit 2 exceeded.", StatusCodes.Status413PayloadTooLarge))
            .Should()
            .BeFalse();
        FormLimitExceeded.Is(null).Should().BeFalse();
    }

    [Fact]
    public async Task should_recognize_the_buffering_stream_refusing_a_buffered_form_over_its_buffer_limit()
    {
        // given - FormOptions.BufferBody on, as the request's form feature reads it
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/x-www-form-urlencoded";
        // Not seekable, as a server's request body is: ASP.NET Core buffers only a body it cannot rewind.
        context.Request.Body = PipeReader
            .Create(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("name=" + new string('a', 64))))
            .AsStream();
        var form = new FormFeature(context.Request, new FormOptions { BufferBody = true, BufferBodyLengthLimit = 16 });

        // when
        var exception = await _CaptureIoAsync(async () => _ = await form.ReadFormAsync(AbortToken));

        // then
        FormLimitExceeded.Is(exception).Should().BeTrue();
    }

    [Fact]
    public void should_recognize_a_synchronous_read_of_the_buffering_stream_over_its_buffer_limit()
    {
        var exception = _CaptureIo(() =>
        {
            using var stream = _BufferingReadStream(_Stream(new string('a', 64)));
            _ = stream.Read(new byte[64], 0, 64);
        });

        FormLimitExceeded.Is(exception).Should().BeTrue();
    }

    [Fact]
    public async Task should_not_recognize_a_dropped_connection_during_a_buffered_read()
    {
        // given - the server's own exception for a client that went away, surfacing through the buffering stream
        var body = Substitute.For<Stream>();
        body.ReadAsync(Arg.Any<Memory<byte>>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<int>>(_ => throw new ConnectionResetException("Connection reset by peer"));

        // when
        var exception = await _CaptureIoAsync(async () =>
        {
            await using var stream = _BufferingReadStream(body);
            _ = await stream.ReadAsync(new byte[64], AbortToken);
        });

        // then
        FormLimitExceeded.Is(exception).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_recognize_the_response_buffering_stream_over_its_limit()
    {
        // given - the response-side buffering stream writes the same message from the same assembly
        var exception = await _CaptureIoAsync(async () =>
        {
            await using var stream = new FileBufferingWriteStream(memoryThreshold: 4, bufferLimit: 16);
            await stream.WriteAsync(new byte[64], AbortToken);
        });

        // then
        exception.Message.Should().Be("Buffer limit exceeded.");
        FormLimitExceeded.Is(exception).Should().BeFalse();
    }

    [Fact]
    public void should_not_recognize_an_io_exception_the_application_throws_with_the_buffer_limit_message()
    {
        var exception = _CaptureIo(() => throw new IOException("Buffer limit exceeded."));

        FormLimitExceeded.Is(exception).Should().BeFalse();
        FormLimitExceeded.Is(new IOException("Buffer limit exceeded.")).Should().BeFalse();
    }

    private static string _Multipart(string headerLine) => $"--b\r\n{headerLine}\r\n\r\nvalue\r\n--b--\r\n";

    private static MemoryStream _Stream(string body) => new(Encoding.UTF8.GetBytes(body));

    private static FileBufferingReadStream _BufferingReadStream(Stream inner) =>
        new(inner, memoryThreshold: 1024, bufferLimit: 16, tempFileDirectoryAccessor: Path.GetTempPath);

    private static IOException _CaptureIo(Action action)
    {
        try
        {
            action();
        }
        catch (IOException e)
        {
            return e;
        }

        throw new InvalidOperationException("The action threw nothing.");
    }

    private static async Task<IOException> _CaptureIoAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (IOException e)
        {
            return e;
        }

        throw new InvalidOperationException("The action threw nothing.");
    }

    private static InvalidDataException _Capture(Action action)
    {
        try
        {
            action();
        }
        catch (InvalidDataException e)
        {
            return e;
        }

        throw new InvalidOperationException("The action threw nothing.");
    }

    private static async Task<InvalidDataException> _CaptureAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (InvalidDataException e)
        {
            return e;
        }

        throw new InvalidOperationException("The action threw nothing.");
    }
}
