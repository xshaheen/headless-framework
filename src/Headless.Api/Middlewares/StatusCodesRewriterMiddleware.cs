// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;

namespace Headless.Api;

/// <summary>
/// Middleware that intercepts bare 400 to 599 responses without a body and rewrites them as structured
/// <c>application/problem+json</c> ProblemDetails responses.
/// </summary>
/// <remarks>
/// It takes the place of ASP.NET Core's status-code pages, which allocate a feature and write to
/// <c>HttpContext.Items</c> on every request, successful ones included.
/// A request carrying an <see cref="IStatusCodeRejectionFeature"/> is offered to that feature first,
/// whatever status the pipeline produced and even when an upstream component already set a
/// <c>Content-Type</c> or <c>Content-Length</c>: the handler that failed the request knows what its
/// rejection must look like, and a feature that accepts owns the whole response. A feature that declines
/// falls through to the bare-status rewrite below, which an endpoint marked with
/// <see cref="ISkipStatusCodePagesMetadata"/> opts out of. The mark does not opt out of a rejection: a tenant mismatch
/// would then answer differently from an unknown tenant and tell a caller which tenants exist.
/// A thrown failure that the exception handler answered without a body, for a client that accepts no JSON, also stays
/// as it is.
/// All writes are routed through <see cref="Microsoft.AspNetCore.Http.IProblemDetailsService"/> when
/// registered, falling back to <c>Results.Problem</c> for minimal-host scenarios.
/// </remarks>
internal sealed class StatusCodesRewriterMiddleware(IProblemDetailsCreator problemDetailsCreator) : IMiddleware
{
    /// <summary>Executes the middleware, rewriting qualifying error responses as ProblemDetails.</summary>
    /// <param name="context">The current HTTP context.</param>
    /// <param name="next">The next middleware delegate.</param>
    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        await next(context).ConfigureAwait(false);

        if (context.Response.HasStarted)
        {
            return;
        }

        var isNonError = context.Response.StatusCode is < 400 or >= 600;
        var rejection = context.Features.Get<IStatusCodeRejectionFeature>();

        if (isNonError && rejection is null)
        {
            return;
        }

        // The response is written after request localization has unwound, so its culture has to be re-applied.
        using var cultureScope = RequestCultureScope.Enter(context);

        // Evaluated before the status-code gate below: a rejection may need to override a status that is not
        // an error at all (a cookie-style scheme forbids with a 302), and the rejection's owner, not this
        // middleware, decides whether it applies.
        if (rejection is not null && await rejection.TryWriteResponseAsync(context).ConfigureAwait(false))
        {
            return;
        }

        // Read again: a rejection that declines may have changed it.
        if (context.Response.StatusCode is < 400 or >= 600)
        {
            return;
        }

        // An upstream component (a consumer's IAuthorizationMiddlewareResultHandler, an endpoint) that already
        // chose a body keeps it: rewriting would clobber an intentional response.
        if (context.Response.ContentLength.HasValue || !string.IsNullOrEmpty(context.Response.ContentType))
        {
            return;
        }

        if (context.GetEndpoint()?.Metadata.GetMetadata<ISkipStatusCodePagesMetadata>() is not null)
        {
            return;
        }

        // The exception handler answered with this status and left the body out on purpose. A body built from the bare
        // status would also describe another failure: a missing order would read as a missing endpoint.
        if (context.Features.Get<AnsweredFailure>() is not null)
        {
            return;
        }

        var problemDetails = context.Response.StatusCode switch
        {
            // Minimal APIs answer a body they cannot bind with a bare 400 unless ThrowOnBadRequest is set.
            StatusCodes.Status400BadRequest => problemDetailsCreator.BadRequest(),
            StatusCodes.Status401Unauthorized => problemDetailsCreator.Unauthorized(),
            StatusCodes.Status403Forbidden => problemDetailsCreator.Forbidden(),
            StatusCodes.Status404NotFound => problemDetailsCreator.EndpointNotFound(),
            // A body over a size limit that a component answered itself (Kestrel's limit read by a Minimal API form
            // binding): without this, ASP.NET Core's default writer titles it in its own wording, unlike the 413 the
            // exception handler writes for the same body.
            StatusCodes.Status413PayloadTooLarge => _Normalized(StatusCodes.Status413PayloadTooLarge),
            // Everything else keeps the title and type ASP.NET Core gives its status; the problem-details service adds
            // the framework's fields when it writes.
            var statusCode => new ProblemDetails { Status = statusCode },
        };

        // WriteAsync assigns the status code it is handed before writing; the status already matches the one
        // being rewritten, so this re-asserts it rather than changing it.
        await TenantCatalogRejectionWriter
            .WriteAsync(context, context.Response.StatusCode, problemDetails)
            .ConfigureAwait(false);
    }

    private ProblemDetails _Normalized(int statusCode)
    {
        var problemDetails = new ProblemDetails { Status = statusCode };
        problemDetailsCreator.Normalize(problemDetails);

        return problemDetails;
    }
}
