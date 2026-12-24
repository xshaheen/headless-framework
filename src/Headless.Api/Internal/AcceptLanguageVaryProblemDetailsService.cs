// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

/// <summary>
/// Adds <c>Accept-Language</c> to the response <c>Vary</c> header before every problem write, then delegates.
/// </summary>
/// <remarks>
/// The <c>CustomizeProblemDetails</c> hook runs only inside a writer that accepts the request, so a client that does not
/// accept JSON (<c>Accept: text/html</c>, or a media type whose parameters no writer matches) skips it, and
/// <c>Results.Problem</c>, the status-code rewriter, and the exception handler then write the localized body
/// themselves. Every one of them asks this service first, so stamping here covers those fallback writes too.
/// </remarks>
internal sealed class AcceptLanguageVaryProblemDetailsService(IProblemDetailsService inner) : IProblemDetailsService
{
    public ValueTask WriteAsync(ProblemDetailsContext context)
    {
        ResponseVary.Append(context.HttpContext.Response, HeaderNames.AcceptLanguage);

        return inner.WriteAsync(context);
    }

    public ValueTask<bool> TryWriteAsync(ProblemDetailsContext context)
    {
        ResponseVary.Append(context.HttpContext.Response, HeaderNames.AcceptLanguage);

        return inner.TryWriteAsync(context);
    }

    /// <summary>Keeps a repeated <c>AddHeadlessProblemDetails()</c> call from wrapping the service twice.</summary>
    internal sealed class RegistrationMarker;
}
