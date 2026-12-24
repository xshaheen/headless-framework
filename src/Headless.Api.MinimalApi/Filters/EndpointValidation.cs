// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>What the Minimal API validation filters share: when to stand aside, and the 422 response.</summary>
internal static class EndpointValidation
{
    /// <summary>
    /// Whether the request already failed to bind. With <c>RouteHandlerOptions.ThrowOnBadRequest</c> off, ASP.NET Core
    /// sets the error status and still runs the endpoint's filters, with default values for the arguments it could not
    /// read, then skips the handler. A filter that validated those arguments would replace the real failure.
    /// </summary>
    public static bool BindingFailed(HttpContext httpContext)
    {
        return httpContext.Response.StatusCode >= StatusCodes.Status400BadRequest;
    }

    /// <summary>Builds the 422 problem response for <paramref name="failures"/> with the request's creator.</summary>
    public static ProblemHttpResult UnprocessableEntity(
        HttpContext httpContext,
        IEnumerable<ValidationFailure> failures
    )
    {
        var creator = httpContext.RequestServices.GetRequiredService<IProblemDetailsCreator>();

        return TypedResults.Problem(creator.UnprocessableEntity(failures.ToErrorDescriptors()));
    }
}
