// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Headless.Api.Options;

/// <summary>
/// Reads the form ahead of MVC's own form value providers and answers a form over its <c>FormOptions</c> limits with
/// 413, as a Minimal API endpoint does, instead of the 400 model-state error MVC turns it into.
/// </summary>
/// <remarks>
/// <para>
/// MVC's form value providers catch the form reader's <see cref="InvalidDataException"/> and file it as a model-state
/// error under the empty key, which the <c>[ApiController]</c> filter answers as a malformed body. This factory runs
/// first and reads the same form, so the form is still read once: the request caches the result for the providers
/// after it. It adds no value provider. A limit error leaves as a 413 <see cref="BadHttpRequestException"/> for
/// <see cref="HeadlessApiExceptionHandler"/>, and so does the server's own 413 for a body over its size limit. Any
/// other form error is left for MVC's providers to report as before.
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
        var request = context.ActionContext.HttpContext.Request;

        if (!request.HasFormContentType || !_ReadsForm(context.ActionContext))
        {
            return;
        }

        try
        {
            await request.ReadFormAsync(context.ActionContext.HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (InvalidDataException e) when (FormLimitExceeded.Is(e))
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
