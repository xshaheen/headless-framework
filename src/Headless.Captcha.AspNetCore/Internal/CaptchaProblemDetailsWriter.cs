// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Captcha.Internal;

internal static class CaptchaProblemDetailsWriter
{
    public static ProblemDetails Create(HttpContext context, CaptchaRejection rejection)
    {
        var error = rejection.Error;
        var creator = context.RequestServices.GetService<IProblemDetailsCreator>();

        if (creator is not null)
        {
            return rejection.StatusCode == StatusCodes.Status503ServiceUnavailable
                ? creator.ServiceUnavailable(detail: error.Description, error: error)
                : creator.BadRequest(detail: error.Description, error: error);
        }

        var isUnavailable = rejection.StatusCode == StatusCodes.Status503ServiceUnavailable;

        var problemDetails = new ProblemDetails
        {
            Status = rejection.StatusCode,
            Type = isUnavailable
                ? HeadlessProblemDetailsConstants.Types.ServiceUnavailable
                : HeadlessProblemDetailsConstants.Types.BadRequest,
            Title = isUnavailable
                ? HeadlessProblemDetailsConstants.Titles.ServiceUnavailable
                : HeadlessProblemDetailsConstants.Titles.BadRequest,
            Detail = error.Description,
            Instance = context.Request.Path.Value,
        };

        problemDetails.Extensions["error"] = error;

        return problemDetails;
    }

    public static Task WriteAsync(HttpContext context, CaptchaRejection rejection)
    {
        // TypedResults.Problem goes through IProblemDetailsService when the host registers one, so the host's
        // customizations (trace id, instance) apply to the rejection too.
        return TypedResults.Problem(Create(context, rejection)).ExecuteAsync(context);
    }
}
