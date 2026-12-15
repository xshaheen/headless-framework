// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Api;

internal sealed class IfMatchEndpointFilter(RequireIfMatchAttribute requirement) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        // Each RequireIfMatch(...) call adds a filter, so every filter enforces the endpoint's last requirement, which
        // is also the one the OpenAPI document reads. The constructor's requirement covers an unrouted invocation.
        var effective =
            context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<RequireIfMatchAttribute>() ?? requirement;
        var problem = IfMatchRequestValidator.Validate(context.HttpContext, effective);

        return problem is null ? await next(context).ConfigureAwait(false) : TypedResults.Problem(problem);
    }
}
