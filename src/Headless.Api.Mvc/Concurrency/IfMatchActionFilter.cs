// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Api;

internal sealed class IfMatchActionFilter : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (
            IfMatchRequirement.Resolve(
                context.ActionDescriptor.EndpointMetadata,
                context.HttpContext.GetEndpoint()?.Metadata
            )
            is not { } requirement
        )
        {
            _ = await next().ConfigureAwait(false);
            return;
        }

        var problem = IfMatchRequestValidator.Validate(context.HttpContext, requirement);
        if (problem is not null)
        {
            context.Result = new ObjectResult(problem) { StatusCode = problem.Status };
            return;
        }

        _ = await next().ConfigureAwait(false);
    }
}
