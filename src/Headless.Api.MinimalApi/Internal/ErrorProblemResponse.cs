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
            : ErrorProblemDetails.GetStatusCode(error);
    }

    public static Task ExecuteAsync(HttpContext httpContext, Error error)
    {
        if (error is MalformedRequestError)
        {
            var creator = httpContext.RequestServices.GetRequiredService<IProblemDetailsCreator>();

            return TypedResults.Problem(creator.BadRequest()).ExecuteAsync(httpContext);
        }

        return error.ToHttpResult(httpContext).ExecuteAsync(httpContext);
    }
}
