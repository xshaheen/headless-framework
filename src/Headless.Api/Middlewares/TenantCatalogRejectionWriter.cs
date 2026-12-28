// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.MultiTenancy;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Headless.Api;

/// <summary>
/// Maps tenant-catalog resolution outcomes to <see cref="ProblemDetails"/> (secure-by-default
/// collapse of unknown/disabled/mismatch into one generic rejection; granular codes only under
/// <see cref="TenantCatalogOptions.DetailedResolutionErrors"/>) and writes them through the same
/// <see cref="IProblemDetailsService"/> + <c>Results.Problem</c> fallback precedent as
/// <c>StatusCodesRewriterMiddleware</c>. Shared by <c>TenantCatalogResolutionMiddleware</c> (pre-auth
/// unknown/disabled/invalid), <c>TenantResolutionMiddleware</c>'s claim-vs-feature fast path, and the
/// post-authorization identifier/claim mismatch rejection <c>StatusCodesRewriterMiddleware</c> invokes.
/// </summary>
internal static class TenantCatalogRejectionWriter
{
    /// <summary>Builds and writes the ProblemDetails response for a non-<see cref="TenantResolutionKind.Resolved"/> outcome.</summary>
    public static Task RejectAsync(
        HttpContext context,
        TenantResolutionKind kind,
        IProblemDetailsCreator problemDetailsCreator,
        bool detailed
    )
    {
        var (statusCode, problemDetails) = BuildOutcome(kind, problemDetailsCreator, detailed);

        return _WriteRejectionAsync(context, statusCode, problemDetails);
    }

    /// <summary>Builds and writes the ProblemDetails response for an identifier/claim mismatch.</summary>
    public static Task RejectMismatchAsync(
        HttpContext context,
        IProblemDetailsCreator problemDetailsCreator,
        bool detailed
    )
    {
        var (statusCode, problemDetails) = BuildMismatch(problemDetailsCreator, detailed);

        return _WriteRejectionAsync(context, statusCode, problemDetails);
    }

    /// <summary>
    /// Writes a tenant rejection. Every tenant-catalog rejection is non-cacheable: 404 is
    /// heuristically cacheable, and the opt-in no-cache middleware may sit downstream of the short-circuit,
    /// so <c>Cache-Control: no-store</c> is stamped here rather than left to pipeline placement.
    /// </summary>
    private static async Task _WriteRejectionAsync(HttpContext context, int statusCode, ProblemDetails problemDetails)
    {
        context.Response.Headers.CacheControl = "no-store";

        await WriteAsync(context, statusCode, problemDetails).ConfigureAwait(false);
    }

    /// <summary>Maps <see cref="TenantResolutionKind.Unknown"/>, <see cref="TenantResolutionKind.Disabled"/>, and <see cref="TenantResolutionKind.Invalid"/> to their rejection status and problem details.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is <see cref="TenantResolutionKind.Resolved"/> or <see cref="TenantResolutionKind.Ignored"/> — neither is a rejection outcome.</exception>
    public static (int StatusCode, ProblemDetails ProblemDetails) BuildOutcome(
        TenantResolutionKind kind,
        IProblemDetailsCreator problemDetailsCreator,
        bool detailed
    )
    {
        return kind switch
        {
            // Shape validation reveals nothing tenant-specific — always its own code/status regardless
            // of the diagnostics option.
            TenantResolutionKind.Invalid => (
                StatusCodes.Status400BadRequest,
                _BadRequest(problemDetailsCreator, TenancyErrors.TenantIdentifierInvalid())
            ),
            TenantResolutionKind.Unknown when detailed => (
                StatusCodes.Status404NotFound,
                problemDetailsCreator.EntityNotFound(error: TenancyErrors.TenantUnknown())
            ),
            TenantResolutionKind.Disabled when detailed => (
                StatusCodes.Status403Forbidden,
                problemDetailsCreator.Forbidden(error: TenancyErrors.TenantDisabled())
            ),
            // Secure-by-default collapse: unknown and disabled are byte-identical to each other (and to
            // the identifier/claim mismatch rejection built by BuildMismatch) so a caller cannot enumerate tenants or
            // their status from response differences.
            TenantResolutionKind.Unknown or TenantResolutionKind.Disabled => (
                StatusCodes.Status404NotFound,
                problemDetailsCreator.EntityNotFound(error: TenancyErrors.TenantResolutionFailed())
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a rejection outcome."),
        };
    }

    /// <summary>Maps the identifier/claim mismatch outcome to its rejection status and problem details.</summary>
    public static (int StatusCode, ProblemDetails ProblemDetails) BuildMismatch(
        IProblemDetailsCreator problemDetailsCreator,
        bool detailed
    )
    {
        return detailed
            ? (
                StatusCodes.Status403Forbidden,
                problemDetailsCreator.Forbidden(error: TenancyErrors.TenantIdentifierMismatch())
            )
            : (
                StatusCodes.Status404NotFound,
                problemDetailsCreator.EntityNotFound(error: TenancyErrors.TenantResolutionFailed())
            );
    }

    /// <summary>Writes <paramref name="problemDetails"/> through <see cref="IProblemDetailsService"/>, falling back to <see cref="Results.Problem(ProblemDetails)"/>.</summary>
    /// <remarks>
    /// Routing writes through <see cref="IProblemDetailsService"/> keeps consumer
    /// <c>CustomizeProblemDetails</c> hooks running; the <see cref="Results.Problem(ProblemDetails)"/>
    /// fallback covers minimal hosts where the service is unregistered or declines to write
    /// (<c>TryWriteAsync</c> returned <see langword="false"/>). Also used by
    /// <c>StatusCodesRewriterMiddleware</c>'s rewrite of a bare 400 to 599, which passes the status code the
    /// response already carries.
    /// </remarks>
    public static async Task WriteAsync(HttpContext context, int statusCode, ProblemDetails problemDetails)
    {
        context.Response.StatusCode = statusCode;

        var service = context.RequestServices.GetService<IProblemDetailsService>();

        if (service is not null)
        {
            var written = await service
                .TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = problemDetails })
                .ConfigureAwait(false);

            if (written)
            {
                return;
            }
        }

        await Results.Problem(problemDetails).ExecuteAsync(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Clears any partial body and representation/redirect headers written before a post-authorization rejection while
    /// preserving <c>Vary</c> (such as <c>Vary: X-Tenant</c> stamped during tenant resolution) and any pre-stamped
    /// <c>Access-Control-*</c> headers so rejection responses stay consistent with pre-auth rejections.
    /// </summary>
    public static void ClearResponsePreservingNegotiationHeaders(HttpResponse response)
    {
        var vary = response.Headers.Vary;
        List<KeyValuePair<string, StringValues>>? corsHeaders = null;

        foreach (var header in response.Headers)
        {
            if (header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase))
            {
                (corsHeaders ??= []).Add(header);
            }
        }

        response.Clear();

        if (vary.Count > 0)
        {
            response.Headers.Vary = vary;
        }

        if (corsHeaders is not null)
        {
            foreach (var (key, value) in corsHeaders)
            {
                response.Headers[key] = value;
            }
        }
    }

    // Leave detail unset so ProblemDetailsCreator.Normalize promotes the localized ErrorDescriptor.Description.
    private static ProblemDetails _BadRequest(IProblemDetailsCreator problemDetailsCreator, ErrorDescriptor error)
    {
        return problemDetailsCreator.BadRequest(error: error);
    }
}
