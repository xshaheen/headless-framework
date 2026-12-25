// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Microsoft.AspNetCore.Mvc;

namespace Headless.Api;

/// <summary>
/// Builds the precondition problems, so a filter that answers before the handler runs and the exception handler that
/// answers a thrown <see cref="IfMatchRequiredException"/> or <see cref="Headless.Primitives.PreconditionFailedException"/> write the same
/// body.
/// </summary>
internal static class PreconditionProblems
{
    /// <summary>The 428 <c>g:if_match_required</c> problem.</summary>
    public static ProblemDetails Required(IProblemDetailsCreator creator)
    {
        return creator.PreconditionRequired(error: GeneralErrors.IfMatchRequired());
    }

    /// <summary>
    /// The 400 <c>g:if_match_invalid</c> problem for a well-formed strong tag whose representation the API does not
    /// accept.
    /// </summary>
    public static ProblemDetails Unsupported(IProblemDetailsCreator creator)
    {
        return creator.BadRequest(ApiMessagesText.Problem.IfMatchUnsupported(), GeneralErrors.IfMatchInvalid());
    }

    /// <summary>The 412 <c>g:precondition_failed</c> problem.</summary>
    public static ProblemDetails Failed(IProblemDetailsCreator creator)
    {
        return creator.PreconditionFailed(error: GeneralErrors.PreconditionFailed());
    }
}
