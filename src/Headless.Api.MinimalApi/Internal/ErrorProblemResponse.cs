// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>Executes the problem-details response of a failed <see cref="Result{T}"/>.</summary>
internal static class ErrorProblemResponse
{
    // Before execution the request's services are out of reach, so an error the application may map reports no
    // status rather than a guessed 409.
    public static int? GetStatusCode(Error error)
    {
        return error is MalformedRequestError
            ? StatusCodes.Status400BadRequest
            : ErrorProblemDetails.GetStatusCode(error, mappings: null);
    }

    public static Task ExecuteAsync(HttpContext httpContext, Error error)
    {
        var creator = httpContext.RequestServices.GetRequiredService<IProblemDetailsCreator>();

        if (error is MalformedRequestError)
        {
            return TypedResults.Problem(creator.BadRequest()).ExecuteAsync(httpContext);
        }

        var problemDetails = ErrorProblemDetails.Create(
            error,
            creator,
            ErrorProblemDetails.GetMappings(httpContext.RequestServices),
            out var retryAfterSeconds,
            out var noStore
        );

        ErrorProblemDetails.ApplyResponseHeaders(httpContext.Response, retryAfterSeconds, noStore);

        return TypedResults.Problem(problemDetails).ExecuteAsync(httpContext);
    }
}
