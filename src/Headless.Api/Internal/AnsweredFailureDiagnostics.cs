// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// Makes <c>ExceptionHandlerMiddleware</c> treat a failure <see cref="HeadlessApiExceptionHandler"/> answered without a
/// body the way it treats one the handler answered with problem details.
/// </summary>
/// <remarks>
/// <para>
/// For a client that does not accept JSON the handler sets the status and leaves the response to the middleware, so an
/// application's <see cref="ExceptionHandlerOptions.ExceptionHandlingPath"/> page still renders. The middleware takes
/// that for an unhandled exception and records it at Error, so its
/// <see cref="ExceptionHandlerOptions.SuppressDiagnosticsCallback"/> reports it as handled here: to the application's
/// callback when there is one, and to ASP.NET Core's default otherwise. A request the server could not read is never
/// recorded, whoever answers it and whatever the application's callback says: the handler logs it at Debug.
/// </para>
/// <para>
/// The middleware also takes a 404 with no body for a misconfigured error page, and throws. Without a page there is
/// nothing to misconfigure and the 404 is the answer, so it is allowed then, and only then.
/// </para>
/// <para>
/// <c>UseExceptionHandler(path)</c> builds its own options instead of reading these, so <c>UseHeadless</c> passes the
/// configured callback through.
/// </para>
/// </remarks>
internal sealed class AnsweredFailureDiagnostics : IPostConfigureOptions<ExceptionHandlerOptions>
{
    public void PostConfigure(string? name, ExceptionHandlerOptions options)
    {
        var next = options.SuppressDiagnosticsCallback;

        options.SuppressDiagnosticsCallback = context =>
        {
            if (IsUnreadableRequest(context.Exception, context.HttpContext.Request))
            {
                return true;
            }

            if (AnsweredFailure.Is(context.HttpContext, context.Exception))
            {
                context = new ExceptionHandlerSuppressDiagnosticsContext
                {
                    HttpContext = context.HttpContext,
                    Exception = context.Exception,
                    ExceptionHandledBy = ExceptionHandledType.ExceptionHandlerService,
                };
            }

            // ASP.NET Core's default when no callback is set: only what an IExceptionHandler handled is suppressed.
            return next?.Invoke(context)
                ?? (context.ExceptionHandledBy == ExceptionHandledType.ExceptionHandlerService);
        };

        if (options is { ExceptionHandler: null, ExceptionHandlingPath.HasValue: false })
        {
            options.AllowStatusCode404Response = true;
        }
    }

    /// <summary>
    /// Whether <paramref name="exception"/> means the client sent a request the server could not read: a
    /// <see cref="BadHttpRequestException"/>, or the form reader refusing a form over its limits or the form
    /// <paramref name="request"/> carries because it could not parse it.
    /// </summary>
    public static bool IsUnreadableRequest(Exception exception, HttpRequest request) =>
        exception is BadHttpRequestException || FormLimitExceeded.Is(exception) || MalformedForm.Is(exception, request);
}

/// <summary>
/// Marks a request whose failure <see cref="HeadlessApiExceptionHandler"/> answered with a status and no body, because
/// the client accepts no JSON.
/// </summary>
/// <param name="exception">The exception that was answered.</param>
internal sealed class AnsweredFailure(Exception exception)
{
    private readonly Exception _exception = exception;

    // The error page runs in the same request and can throw an exception of its own, which nothing answered.
    public static bool Is(HttpContext httpContext, Exception exception) =>
        ReferenceEquals(httpContext.Features.Get<AnsweredFailure>()?._exception, exception);
}
