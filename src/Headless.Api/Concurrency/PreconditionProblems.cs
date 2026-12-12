// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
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
        return creator.PreconditionRequired(error: GeneralMessageDescriber.IfMatchRequired());
    }

    /// <summary>The 412 <c>g:precondition_failed</c> problem.</summary>
    public static ProblemDetails Failed(IProblemDetailsCreator creator)
    {
        return creator.PreconditionFailed(error: GeneralMessageDescriber.PreconditionFailed());
    }
}
