// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;

namespace Headless.Api;

internal sealed class EntityTagResponseEndpointFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var result = await next(context).ConfigureAwait(false);
        var unwrappedResult = result;
        while (unwrappedResult is INestedHttpResult nested)
        {
            unwrappedResult = nested.Result;
        }

        // A typed result carries the body in Value; a handler that returns its body directly is the body itself.
        var body = unwrappedResult is not IHasEntityTag and IValueHttpResult valueResult
            ? valueResult.Value
            : unwrappedResult;

        EntityTagResponseWriter.Register(context.HttpContext, body);

        return result;
    }
}
