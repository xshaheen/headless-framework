// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

internal static class IfMatchRequestValidator
{
    public static ProblemDetails? Validate(HttpContext context, RequireIfMatchAttribute requirement)
    {
        var value = context.Request.Headers[HeaderNames.IfMatch];

        if (
            requirement.AllowCreateOnly
            && context.Request.Headers.TryGetValue(HeaderNames.IfNoneMatch, out var ifNoneMatch)
        )
        {
            // Only the wildcard states "create it only when none exists"; a concrete tag asks a question about a
            // representation the framework never sees, and If-Match beside it contradicts the create-only intent.
            if (value.Count != 0 || ifNoneMatch.Count != 1 || ifNoneMatch[0].AsSpan().Trim() is not "*")
            {
                var invalidNoneMatch = GeneralMessageDescriber.IfNoneMatchInvalid();

                return context
                    .RequestServices.GetRequiredService<IProblemDetailsCreator>()
                    .BadRequest(invalidNoneMatch.Description, invalidNoneMatch);
            }

            context.RequestServices.GetRequiredService<IfMatchContext>().IsCreateOnly = true;
            return null;
        }

        if (value.Count == 0)
        {
            return CreateRequiredProblem(context.RequestServices.GetRequiredService<IProblemDetailsCreator>());
        }

        if (value.Count != 1 || !EntityTag.TryParse(value[0], out var entityTag) || entityTag.IsWeak)
        {
            var invalid = GeneralMessageDescriber.IfMatchInvalid();

            return context
                .RequestServices.GetRequiredService<IProblemDetailsCreator>()
                .BadRequest(invalid.Description, invalid);
        }

        var options = context.RequestServices.GetRequiredService<IOptions<EntityTagConcurrencyOptions>>().Value;
        if (options.IfMatchValidator is not null && !options.IfMatchValidator(entityTag))
        {
            return context
                .RequestServices.GetRequiredService<IProblemDetailsCreator>()
                .BadRequest(Messages.problem_if_match_unsupported, GeneralMessageDescriber.IfMatchInvalid());
        }

        context.RequestServices.GetRequiredService<IfMatchContext>().EntityTag = entityTag;
        return null;
    }

    /// <summary>
    /// Builds the 428 <c>g:if_match_required</c> problem that the filters write before the handler runs and the
    /// exception handler writes for <see cref="IfMatchRequiredException"/>, so both answers look alike.
    /// </summary>
    public static ProblemDetails CreateRequiredProblem(IProblemDetailsCreator creator)
    {
        var required = GeneralMessageDescriber.IfMatchRequired();
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status428PreconditionRequired,
            Title = "Precondition Required",
            Detail = required.Description,
            Extensions = { ["error"] = required },
        };
        creator.Normalize(problem);
        return problem;
    }
}
