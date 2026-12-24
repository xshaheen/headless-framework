// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace Headless.Api;

internal static class EntityTagResponseWriter
{
    /// <summary>
    /// Writes the <c>ETag</c> of <paramref name="value"/> on a successful response: the value's own tag when it
    /// implements <see cref="IHasEntityTag"/>, or the tag of the value a single-value envelope wraps.
    /// </summary>
    public static void Register(HttpContext context, object? value)
    {
        // An envelope cannot implement IHasEntityTag only when its T does, so the writer looks inside it instead.
        var entityTagged = value switch
        {
            IHasEntityTag direct => direct,
            IDataEnvelope { Data: IHasEntityTag wrapped } => wrapped,
            _ => null,
        };

        if (entityTagged is null)
        {
            return;
        }

        context.Response.OnStarting(
            static state =>
            {
                var (httpContext, tagged) = ((HttpContext Context, IHasEntityTag Tagged))state;
                if (
                    httpContext.Response.StatusCode
                        is >= StatusCodes.Status200OK
                            and < StatusCodes.Status300MultipleChoices
                    && !httpContext.Response.Headers.ContainsKey(HeaderNames.ETag)
                )
                {
                    httpContext.Response.Headers.ETag = tagged.GetEntityTag().HeaderValue;
                }

                return Task.CompletedTask;
            },
            (context, entityTagged)
        );
    }
}
