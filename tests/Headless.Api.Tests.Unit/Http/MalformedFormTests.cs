// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;

namespace Tests.Http;

public sealed class MalformedFormTests : TestBase
{
    [Fact]
    public async Task should_recognize_the_form_feature_refusing_multipart_without_a_boundary()
    {
        var exception = await _CaptureAsync(() => _ReadFormAsync("multipart/form-data", "name=a"));

        MalformedForm.Is(exception).Should().BeTrue();
    }

    [Fact]
    public async Task should_recognize_the_multipart_reader_refusing_a_malformed_header_that_echoes_limit_text()
    {
        // given - the reader echoes the offending header line, so the message the client controls reads like a limit
        var exception = await _CaptureAsync(async () =>
        {
            await using var body = _Stream("--b\r\nForm value count limit 1 exceeded.\r\n\r\nvalue\r\n--b--\r\n");
            var reader = new MultipartReader("b", body);
            await reader.ReadNextSectionAsync(AbortToken);
        });

        // then - still malformed, not over a limit
        MalformedForm.Is(exception).Should().BeTrue();
    }

    [Fact]
    public void should_not_recognize_the_form_reader_refusing_a_form_over_its_limits()
    {
        var exception = _Capture(() =>
        {
            using var reader = new FormReader("a=1&b=2&c=3") { ValueCountLimit = 2 };
            reader.ReadForm();
        });

        MalformedForm.Is(exception).Should().BeFalse();
        FormLimitExceeded.Is(exception).Should().BeTrue();
    }

    [Fact]
    public void should_not_recognize_an_invalid_data_exception_the_application_throws()
    {
        // given - thrown from this assembly, with the message the form feature writes for a missing boundary
        var exception = _Capture(() => throw new InvalidDataException("Missing content-type boundary."));

        // then
        MalformedForm.Is(exception).Should().BeFalse();
    }

    [Fact]
    public void should_not_recognize_an_invalid_data_exception_that_was_never_thrown()
    {
        MalformedForm.Is(new InvalidDataException("Missing content-type boundary.")).Should().BeFalse();
    }

    [Fact]
    public void should_not_recognize_another_exception_type_or_null()
    {
        MalformedForm
            .Is(new BadHttpRequestException("Missing content-type boundary.", StatusCodes.Status400BadRequest))
            .Should()
            .BeFalse();
        MalformedForm.Is(null).Should().BeFalse();
    }

    private static async Task _ReadFormAsync(string contentType, string body)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = contentType;
        context.Request.Body = _Stream(body);
        await new FormFeature(context.Request).ReadFormAsync(AbortToken);
    }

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
