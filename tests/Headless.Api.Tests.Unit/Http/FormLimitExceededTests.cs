// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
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
    public void should_not_recognize_an_invalid_data_exception_thrown_outside_the_form_reader()
    {
        var exception = _Capture(() => throw new InvalidDataException("Form value count limit 2 exceeded."));

        FormLimitExceeded.Is(exception).Should().BeFalse();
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

    private static string _Multipart(string headerLine) => $"--b\r\n{headerLine}\r\n\r\nvalue\r\n--b--\r\n";

    private static MemoryStream _Stream(string body) => new(Encoding.UTF8.GetBytes(body));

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
