// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Headless.Api;

/// <summary>
/// Builds the precondition problems, so a filter that answers before the handler runs and the exception handler that
/// answers a thrown <see cref="IfMatchRequiredException"/> or <see cref="PreconditionFailedException"/> write the same
/// body.
/// </summary>
internal static class PreconditionProblems
{
    /// <summary>The 428 <c>g:if_match_required</c> problem.</summary>
    public static ProblemDetails Required(IProblemDetailsCreator creator)
    {
        return _Create(
            creator,
            StatusCodes.Status428PreconditionRequired,
            "Precondition Required",
            GeneralMessageDescriber.IfMatchRequired()
        );
    }

    /// <summary>The 412 <c>g:precondition_failed</c> problem.</summary>
    public static ProblemDetails Failed(IProblemDetailsCreator creator)
    {
        return _Create(
            creator,
            StatusCodes.Status412PreconditionFailed,
            "Precondition Failed",
            GeneralMessageDescriber.PreconditionFailed()
        );
    }

    private static ProblemDetails _Create(
        IProblemDetailsCreator creator,
        int status,
        string title,
        ErrorDescriptor error
    )
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = error.Description,
            Extensions = { ["error"] = error },
        };
        creator.Normalize(problem);
        return problem;
    }
}
