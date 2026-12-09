// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Headless.Api;

internal sealed class IfMatchActionFilter : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (_GetRequirement(context) is not { } requirement)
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

    // An attribute on the action or its controller is more specific than a MapControllers() convention, so it decides
    // whenever there is one: the routed endpoint lists convention metadata after the attributes, where GetMetadata
    // would let a blanket convention override an action's own AllowCreateOnly. Among the attributes, the last one is
    // the action's. The convention, which the action descriptor never sees, applies only to an action with neither.
    private static RequireIfMatchAttribute? _GetRequirement(ActionExecutingContext context)
    {
        var actionMetadata = context.ActionDescriptor.EndpointMetadata;

        for (var index = actionMetadata.Count - 1; index >= 0; index--)
        {
            if (actionMetadata[index] is RequireIfMatchAttribute requirement)
            {
                return requirement;
            }
        }

        return context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<RequireIfMatchAttribute>();
    }
}
