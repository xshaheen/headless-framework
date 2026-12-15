// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// Hands a buffered form over its <c>FormOptions.BufferBodyLengthLimit</c> to <see cref="HeadlessApiExceptionHandler"/>
/// as a 413 when the component that read it answered a bare 400 instead.
/// </summary>
/// <remarks>
/// <para>
/// A Minimal API endpoint that binds a form catches the <see cref="IOException"/> the buffering stream throws, treats it
/// as a failed read, and answers a bare 400 without throwing, whatever <see cref="RouteHandlerOptions.ThrowOnBadRequest"/>
/// says. Every other form limit reaches the exception handler as a 413, so this one is recovered after the endpoint
/// ran: the form feature caches its failed read, and a bare 400 on a request whose cached read failed that way leaves
/// as a 413 <see cref="BadHttpRequestException"/>.
/// </para>
/// <para>
/// Looking at the cached read never reads the body. It passes a canceled token, which stops a read that never started
/// before any I/O, and clears that canceled read again so a later reader reads the form as usual.
/// </para>
/// <para>
/// Like the MVC side, it acts only while <see cref="RouteHandlerOptions.ThrowOnBadRequest"/> is on, so an application
/// that turns the option off keeps the 400 on both stacks.
/// </para>
/// </remarks>
internal sealed class BufferedFormLimitMiddleware(
    RequestDelegate next,
    IOptions<RouteHandlerOptions> routeHandlerOptions
)
{
    private static readonly CancellationToken _ReadNothing = new(canceled: true);

    public async Task InvokeAsync(HttpContext context)
    {
        await next(context).ConfigureAwait(false);

        var response = context.Response;

        if (
            response.StatusCode != StatusCodes.Status400BadRequest
            || response.HasStarted
            || response.ContentLength.HasValue
            || !string.IsNullOrEmpty(response.ContentType)
            // Only a body the form feature buffered has a buffer limit to exceed.
            || context.Request.Body is not FileBufferingReadStream
            || !routeHandlerOptions.Value.ThrowOnBadRequest
            || context.Features.Get<IFormFeature>() is not { } form
        )
        {
            return;
        }

        try
        {
            await form.ReadFormAsync(_ReadNothing).ConfigureAwait(false);
        }
        catch (IOException e) when (FormLimitExceeded.Is(e))
        {
            throw new BadHttpRequestException(
                "The request form exceeds its limits.",
                StatusCodes.Status413PayloadTooLarge,
                e
            );
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
        {
            // Nothing had read the form, or it was refused before any I/O: the cached failure is this look's own, so
            // a later reader must not inherit it.
            form.Form = null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            // Any other failed read is the one the 400 already answers.
        }
    }
}
