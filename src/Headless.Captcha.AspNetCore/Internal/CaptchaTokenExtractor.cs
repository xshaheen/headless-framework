// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace Headless.Captcha.Internal;

internal static class CaptchaTokenExtractor
{
    private static readonly string[] _DefaultFormFieldNames = ["cf-turnstile-response", "g-recaptcha-response"];

    public static async ValueTask<CaptchaToken> ExtractAsync(HttpRequest request, CaptchaAspNetCoreOptions options)
    {
        var header = request.Headers[options.HeaderName];

        if (header.Count > 1)
        {
            return CaptchaToken.Unreadable;
        }

        if (header.Count == 1 && !string.IsNullOrWhiteSpace(header[0]))
        {
            return CaptchaToken.Found(header[0]!);
        }

        if (!options.AllowFormToken)
        {
            return CaptchaToken.Missing;
        }

        // ASP.NET Core throws when anything reads the form of a request that failed its cross-site or antiforgery check,
        // HasFormContentType included. The request is refused here, because an endpoint that binds no form would otherwise
        // run without its captcha check.
        if (request.HttpContext.Features.Get<IAntiforgeryValidationFeature>() is { IsValid: false })
        {
            return CaptchaToken.Unreadable;
        }

        if (!request.HasFormContentType)
        {
            return CaptchaToken.Missing;
        }

        var isMultipart = _IsMultipart(request);

        if (isMultipart && !options.AllowMultipartFormToken)
        {
            return CaptchaToken.Missing;
        }

        var form = isMultipart
            ? await _ReadMultipartFormAsync(request).ConfigureAwait(false)
            : await _ReadUrlEncodedFormAsync(request, options).ConfigureAwait(false);

        if (form is null)
        {
            return CaptchaToken.Unreadable;
        }

        var fieldNames = options.FormFieldNames.Count == 0 ? _DefaultFormFieldNames : options.FormFieldNames;

        foreach (var fieldName in fieldNames)
        {
            var values = form[fieldName];

            if (values.Count > 1)
            {
                return CaptchaToken.Unreadable;
            }

            if (values.Count == 1 && !string.IsNullOrWhiteSpace(values[0]))
            {
                return CaptchaToken.Found(values[0]!);
            }
        }

        return CaptchaToken.Missing;
    }

    private static async ValueTask<IFormCollection?> _ReadMultipartFormAsync(HttpRequest request)
    {
        try
        {
            // The application's own form limits apply: this is the same read model binding does next, and the parsed
            // form is cached for it.
            return await request.ReadFormAsync(request.HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static async ValueTask<IFormCollection?> _ReadUrlEncodedFormAsync(
        HttpRequest request,
        CaptchaAspNetCoreOptions options
    )
    {
        var cancellationToken = request.HttpContext.RequestAborted;

        if (request.ContentLength > options.MaxFormBodyBytes)
        {
            return null;
        }

        var formOptions = new FormOptions
        {
            // Buffering with a length limit is what caps a chunked body that declares no Content-Length.
            BufferBody = true,
            BufferBodyLengthLimit = options.MaxFormBodyBytes,
            ValueLengthLimit = options.MaxFormBodyBytes,
        };

        try
        {
            return await request.ReadFormAsync(formOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        catch (IOException e) when (e is not BadHttpRequestException && !cancellationToken.IsCancellationRequested)
        {
            // The buffered body passed BufferBodyLengthLimit.
            return null;
        }
    }

    private static bool _IsMultipart(HttpRequest request)
    {
        return MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType)
            && mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase);
    }
}
