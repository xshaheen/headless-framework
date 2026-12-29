// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Tests;

public sealed class AnsweredFailureDiagnosticsTests : TestBase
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

    // The handler gave the status and left the body to the middleware, which then reports nobody handled the failure.
    [Theory]
    [InlineData(ExceptionHandledType.Unhandled)]
    [InlineData(ExceptionHandledType.ExceptionHandlingPath)]
    public void should_suppress_a_failure_the_handler_answered_without_a_body(ExceptionHandledType handledBy)
    {
        // given
        var options = _PostConfigure(new ExceptionHandlerOptions());
        Exception exception = Error.NotFound("order:not_found", "The order does not exist.");
        var context = _Context(exception, handledBy);
        context.HttpContext.Features.Set(new AnsweredFailure(exception));

        // then
        options.SuppressDiagnosticsCallback!(context).Should().BeTrue();
    }

    [Fact]
    public void should_tell_the_app_callback_that_the_handler_answered_the_failure()
    {
        // given
        ExceptionHandlerSuppressDiagnosticsContext? seen = null;
        var options = _PostConfigure(
            new ExceptionHandlerOptions
            {
                SuppressDiagnosticsCallback = context =>
                {
                    seen = context;
                    return false;
                },
            }
        );
        Exception exception = Error.NotFound("order:not_found", "The order does not exist.");
        var context = _Context(exception, ExceptionHandledType.Unhandled);
        context.HttpContext.Features.Set(new AnsweredFailure(exception));

        // when
        var suppressed = options.SuppressDiagnosticsCallback!(context);

        // then
        suppressed.Should().BeFalse();
        seen!.ExceptionHandledBy.Should().Be(ExceptionHandledType.ExceptionHandlerService);
        seen.Exception.Should().BeSameAs(exception);
        seen.HttpContext.Should().BeSameAs(context.HttpContext);
    }

    [Fact]
    public void should_record_an_exception_the_error_page_throws_while_it_renders_an_answered_failure()
    {
        // given
        var options = _PostConfigure(new ExceptionHandlerOptions());
        var context = _Context(new InvalidOperationException("page fault"), ExceptionHandledType.Unhandled);
        context.HttpContext.Features.Set(
            new AnsweredFailure(Error.NotFound("order:not_found", "The order does not exist."))
        );

        // then
        options.SuppressDiagnosticsCallback!(context).Should().BeFalse();
    }

    // ASP.NET Core throws for a 404 with no body, because an error page that is not mapped answers exactly that.
    [Fact]
    public void should_allow_a_404_without_a_body_only_when_the_app_has_no_error_page()
    {
        _PostConfigure(new ExceptionHandlerOptions()).AllowStatusCode404Response.Should().BeTrue();
        _PostConfigure(new ExceptionHandlerOptions { ExceptionHandlingPath = "/error" })
            .AllowStatusCode404Response.Should()
            .BeFalse();
        _PostConfigure(new ExceptionHandlerOptions { ExceptionHandler = _ => Task.CompletedTask })
            .AllowStatusCode404Response.Should()
            .BeFalse();
    }

    private static ExceptionHandlerOptions _PostConfigure(ExceptionHandlerOptions options)
    {
        new AnsweredFailureDiagnostics().PostConfigure(name: null, options);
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
