// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Tests;

public sealed class UnreadableRequestDiagnosticsTests : TestBase
{
    [Fact]
    public void should_suppress_an_unreadable_request_even_when_the_app_asks_to_record_every_exception()
    {
        // given - the app's own callback records everything, and the app's error page answered the request
        var options = _PostConfigure(new ExceptionHandlerOptions { SuppressDiagnosticsCallback = static _ => false });

        // when
        var suppressed = options.SuppressDiagnosticsCallback!(
            _Context(
                new BadHttpRequestException("bad form", StatusCodes.Status400BadRequest),
                ExceptionHandledType.ExceptionHandlingPath
            )
        );

        // then
        suppressed.Should().BeTrue();
    }

    [Fact]
    public async Task should_suppress_a_malformed_form_read_by_middleware_even_when_the_app_asks_to_record_every_exception()
    {
        // given - the form reader's own error for multipart without a boundary, as middleware calling ReadFormAsync
        // gets it, and an app callback that records everything
        var request = new DefaultHttpContext().Request;
        request.ContentType = "multipart/form-data";
        request.Body = new MemoryStream("name=a"u8.ToArray());
        var malformed = await FluentActions
            .Awaiting(() => new FormFeature(request).ReadFormAsync(AbortToken))
            .Should()
            .ThrowExactlyAsync<InvalidDataException>();
        var options = _PostConfigure(new ExceptionHandlerOptions { SuppressDiagnosticsCallback = static _ => false });

        // when
        var suppressed = options.SuppressDiagnosticsCallback!(
            _Context(malformed.Which, ExceptionHandledType.ExceptionHandlingPath, "multipart/form-data")
        );

        // then
        suppressed.Should().BeTrue();
    }

    [Fact]
    public async Task should_defer_to_the_app_callback_for_a_form_reader_error_on_a_request_that_is_not_a_form()
    {
        // given - the same reader error, raised while the app parses another service's reply during a JSON request
        var upstream = new DefaultHttpContext().Request;
        upstream.ContentType = "multipart/form-data";
        upstream.Body = new MemoryStream("name=a"u8.ToArray());
        var malformed = await FluentActions
            .Awaiting(() => new FormFeature(upstream).ReadFormAsync(AbortToken))
            .Should()
            .ThrowExactlyAsync<InvalidDataException>();
        var options = _PostConfigure(new ExceptionHandlerOptions { SuppressDiagnosticsCallback = static _ => false });

        // when
        var suppressed = options.SuppressDiagnosticsCallback!(
            _Context(malformed.Which, ExceptionHandledType.ExceptionHandlingPath, "application/json")
        );

        // then - a server-side failure, so the app's decision to record it stands
        suppressed.Should().BeFalse();
    }

    [Fact]
    public void should_defer_to_the_app_callback_for_an_invalid_data_exception_the_app_throws()
    {
        // given
        var options = _PostConfigure(new ExceptionHandlerOptions { SuppressDiagnosticsCallback = static _ => false });
        InvalidDataException appError;
        try
        {
            throw new InvalidDataException("Missing content-type boundary.");
        }
        catch (InvalidDataException e)
        {
            appError = e;
        }

        // when
        var suppressed = options.SuppressDiagnosticsCallback!(
            _Context(appError, ExceptionHandledType.ExceptionHandlingPath)
        );

        // then
        suppressed.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_defer_to_the_app_callback_for_any_other_exception(bool appDecision)
    {
        // given
        var options = _PostConfigure(new ExceptionHandlerOptions { SuppressDiagnosticsCallback = _ => appDecision });

        // when
        var suppressed = options.SuppressDiagnosticsCallback!(
            _Context(new InvalidOperationException("server fault"), ExceptionHandledType.ExceptionHandlerService)
        );

        // then
        suppressed.Should().Be(appDecision);
    }

    [Theory]
    [InlineData(ExceptionHandledType.ExceptionHandlerService, true)]
    [InlineData(ExceptionHandledType.ExceptionHandlingPath, false)]
    [InlineData(ExceptionHandledType.Unhandled, false)]
    public void should_keep_asp_net_core_default_for_any_other_exception_when_the_app_sets_no_callback(
        ExceptionHandledType handledBy,
        bool expected
    )
    {
        // given - ASP.NET Core suppresses only what an IExceptionHandler handled
        var options = _PostConfigure(new ExceptionHandlerOptions());

        // when
        var suppressed = options.SuppressDiagnosticsCallback!(
            _Context(new InvalidOperationException("server fault"), handledBy)
        );

        // then
        suppressed.Should().Be(expected);
    }

    private static ExceptionHandlerOptions _PostConfigure(ExceptionHandlerOptions options)
    {
        new UnreadableRequestDiagnostics().PostConfigure(name: null, options);
        return options;
    }

    private static ExceptionHandlerSuppressDiagnosticsContext _Context(
        Exception exception,
        ExceptionHandledType handledBy,
        string? contentType = null
    )
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.ContentType = contentType;

        return new()
        {
            HttpContext = httpContext,
            Exception = exception,
            ExceptionHandledBy = handledBy,
        };
    }
}
