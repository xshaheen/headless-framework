// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Headless.Api;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;

namespace Tests.Http;

public sealed class BufferedFormLimitMiddlewareTests : TestBase
{
    private const int _BufferBodyLengthLimit = 16;
    private static readonly string _OversizedForm = "name=" + new string('a', _BufferBodyLengthLimit * 4);

    [Fact]
    public async Task should_throw_413_when_a_component_answered_a_bare_400_for_a_form_over_its_buffer_limit()
    {
        // given - a reader that turns the failed read into a bare 400, as a Minimal API form binding does
        var context = _BufferedFormContext(_OversizedForm);
        var middleware = _Middleware(_ReadFormOrAnswer400);

        // when
        var act = () => middleware.InvokeAsync(context);

        // then
        var thrown = await act.Should().ThrowExactlyAsync<BadHttpRequestException>();
        thrown.Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        FormLimitExceeded.Is(thrown.Which.InnerException).Should().BeTrue();
    }

    [Fact]
    public async Task should_keep_the_400_when_the_form_was_read_within_its_buffer_limit()
    {
        // given - the endpoint read the form and rejected it for its own reason
        var context = _BufferedFormContext("name=a");
        var middleware = _Middleware(async c =>
        {
            await c.Request.ReadFormAsync(AbortToken);
            c.Response.StatusCode = StatusCodes.Status400BadRequest;
        });

        // when
        await middleware.InvokeAsync(context);

        // then
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task should_keep_the_400_and_leave_the_form_readable_when_nothing_read_it()
    {
        // given - the app buffered the body itself, and the endpoint answered 400 without reading the form
        var context = _BufferedFormContext("name=a");
        context.Request.EnableBuffering();
        var middleware = _Middleware(c =>
        {
            c.Response.StatusCode = StatusCodes.Status400BadRequest;
            return Task.CompletedTask;
        });

        // when
        await middleware.InvokeAsync(context);

        // then - the look at the cached read read nothing and left nothing cached for a later reader
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        var form = await context.Request.ReadFormAsync(AbortToken);
        form["name"].ToString().Should().Be("a");
    }

    [Fact]
    public async Task should_keep_the_400_when_the_client_dropped_the_connection_during_a_buffered_read()
    {
        // given - the server's own exception for a client that went away, surfacing through the buffering stream
        var context = _BufferedFormContext("name=a");
        var body = Substitute.For<Stream>();
        body.ReadAsync(Arg.Any<Memory<byte>>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<int>>(_ => throw new ConnectionResetException("Connection reset by peer"));
        context.Request.Body = body;
        var middleware = _Middleware(_ReadFormOrAnswer400);

        // when
        await middleware.InvokeAsync(context);

        // then
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task should_keep_the_400_when_the_app_turns_throw_on_bad_request_off()
    {
        // given
        var context = _BufferedFormContext(_OversizedForm);
        var middleware = _Middleware(_ReadFormOrAnswer400, throwOnBadRequest: false);

        // when
        await middleware.InvokeAsync(context);

        // then - the same 400 a form over any other limit gets with the option off
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task should_keep_a_400_that_carries_its_own_body()
    {
        // given - the component wrote its own answer, which a rewrite would clobber
        var context = _BufferedFormContext(_OversizedForm);
        var middleware = _Middleware(async c =>
        {
            await _ReadFormOrAnswer400(c);
            c.Response.ContentType = "text/plain";
        });

        // when
        await middleware.InvokeAsync(context);

        // then
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private static async Task _ReadFormOrAnswer400(HttpContext context)
    {
        try
        {
            await context.Request.ReadFormAsync(AbortToken);
        }
        catch (IOException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
        }
    }

    private static BufferedFormLimitMiddleware _Middleware(RequestDelegate next, bool throwOnBadRequest = true) =>
        new(next, Options.Create(new RouteHandlerOptions { ThrowOnBadRequest = throwOnBadRequest }));

    private static DefaultHttpContext _BufferedFormContext(string body)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/x-www-form-urlencoded";
        // Not seekable, as a server's request body is: ASP.NET Core buffers only a body it cannot rewind.
        context.Request.Body = PipeReader.Create(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(body))).AsStream();
        context.Features.Set<IFormFeature>(
            new FormFeature(
                context.Request,
                new FormOptions { BufferBody = true, BufferBodyLengthLimit = _BufferBodyLengthLimit }
            )
        );

        return context;
    }
}
