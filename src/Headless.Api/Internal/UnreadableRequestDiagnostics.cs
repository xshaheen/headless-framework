// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// Keeps <c>ExceptionHandlerMiddleware</c> from logging a request the server could not read as an unhandled server
/// error, whoever answers it.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="HeadlessApiExceptionHandler"/> logs such a request at Debug and answers it with problem details when the
/// client accepts JSON. For a client that does not, it sets the status and leaves the response to the middleware, so an
/// application's <see cref="ExceptionHandlerOptions.ExceptionHandlingPath"/> page still renders. The middleware then
/// records the exception at Error unless its <see cref="ExceptionHandlerOptions.SuppressDiagnosticsCallback"/> says
/// otherwise; this callback says so for an unreadable request and defers to the application's callback, or to ASP.NET
/// Core's default, for everything else.
/// </para>
/// <para>
/// <c>UseExceptionHandler(path)</c> builds its own options instead of reading these, so <c>UseHeadless</c> passes the
/// configured callback through.
/// </para>
/// </remarks>
internal sealed class UnreadableRequestDiagnostics : IPostConfigureOptions<ExceptionHandlerOptions>
{
    public void PostConfigure(string? name, ExceptionHandlerOptions options)
    {
        var next = options.SuppressDiagnosticsCallback;

        options.SuppressDiagnosticsCallback = context =>
            IsUnreadableRequest(context.Exception, context.HttpContext.Request)
            // ASP.NET Core's default when no callback is set: only what an IExceptionHandler handled is suppressed.
            || (next?.Invoke(context) ?? (context.ExceptionHandledBy == ExceptionHandledType.ExceptionHandlerService));
    }

    /// <summary>
    /// Whether <paramref name="exception"/> means the client sent a request the server could not read: a
    /// <see cref="BadHttpRequestException"/>, or the form reader refusing a form over its limits or the form
    /// <paramref name="request"/> carries because it could not parse it.
    /// </summary>
    public static bool IsUnreadableRequest(Exception exception, HttpRequest request) =>
        exception is BadHttpRequestException || FormLimitExceeded.Is(exception) || MalformedForm.Is(exception, request);
}
