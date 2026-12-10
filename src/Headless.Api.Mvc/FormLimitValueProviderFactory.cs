// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Api.Options;

/// <summary>
/// Reads the form ahead of MVC's own form value providers and answers a form over its <c>FormOptions</c> limits with
/// 413, as a Minimal API endpoint does, instead of the 400 model-state error MVC turns it into.
/// </summary>
/// <remarks>
/// <para>
/// MVC's form value providers catch the form reader's <see cref="InvalidDataException"/>, and the
/// <see cref="IOException"/> of the stream that buffers a form when <c>FormOptions.BufferBody</c> is on, and file it as
/// a model-state error under the empty key, which the <c>[ApiController]</c> filter answers as a malformed body. This
/// factory runs first and reads the same form, so the form is still read once: the request caches the result for the providers
/// after it. It adds no value provider. A limit error leaves as a 413 <see cref="BadHttpRequestException"/> for
/// <see cref="HeadlessApiExceptionHandler"/>, and so does the server's own 413 for a body over its size limit. Any
/// other form error is left for MVC's providers to report as before.
/// </para>
/// <para>
/// It throws only where a Minimal API binding failure is thrown too: when <see cref="RouteHandlerOptions.ThrowOnBadRequest"/>
/// is on, which <c>UseHeadless</c> sets when it adds the exception handler middleware. Otherwise (no <c>UseHeadless</c>,
/// its exception handler step off, or the application turned the option off) MVC answers as it always has.
/// </para>
/// <para>
/// An action whose filters removed MVC's form value providers, to stream a large upload without buffering it, is
/// left alone: reading the form here would buffer it.
/// </para>
/// </remarks>
internal sealed class FormLimitValueProviderFactory : IValueProviderFactory
{
    public async Task CreateValueProviderAsync(ValueProviderFactoryContext context)
    {
        var httpContext = context.ActionContext.HttpContext;
        var request = httpContext.Request;

        if (!request.HasFormContentType || !_ThrowsToHandler(httpContext) || !_ReadsForm(context.ActionContext))
        {
            return;
        }

        try
        {
            await request.ReadFormAsync(httpContext.RequestAborted).ConfigureAwait(false);
        }
        // The form reader's InvalidDataException, or the IOException of the stream that buffers a form when
        // FormOptions.BufferBody is on: MVC's providers file either as a 400.
        catch (Exception e) when (FormLimitExceeded.Is(e))
        {
            throw new BadHttpRequestException(
                "The request form exceeds its limits.",
                StatusCodes.Status413PayloadTooLarge,
                e
            );
        }
        catch (Exception e) when (e is InvalidDataException or (IOException and not BadHttpRequestException))
        {
            // A malformed form or a dropped connection: MVC's form value providers read the cached failure next and
            // report it as they always have. A BadHttpRequestException (a body over the server's size limit) leaves
            // with its own status instead of the 400 those providers would file it as.
        }
    }

    // Without the exception handler middleware a thrown failure reaches the server, which closes the connection.
    private static bool _ThrowsToHandler(HttpContext httpContext) =>
        httpContext.RequestServices.GetService<IOptions<RouteHandlerOptions>>()?.Value.ThrowOnBadRequest == true;

    private static bool _ReadsForm(ActionContext actionContext)
    {
        // Outside a controller there is no per-request list to check, so the form is read as MVC's providers would.
        if (actionContext is not ControllerContext controller)
        {
            return true;
        }

        foreach (var factory in controller.ValueProviderFactories)
        {
            if (factory is FormValueProviderFactory or FormFileValueProviderFactory or JQueryFormValueProviderFactory)
            {
                return true;
            }
        }

        return false;
    }
}
