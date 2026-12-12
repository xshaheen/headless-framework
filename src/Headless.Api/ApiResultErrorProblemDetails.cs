// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// The one mapping from an <see cref="ApiResultError"/> to its problem-details response, shared by the Minimal API and
/// MVC result conversions, so the two never disagree on which status an error kind gets.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="NotFoundError"/> 404, <see cref="ValidationError"/> 422, <see cref="ForbiddenError"/> 403,
/// <see cref="UnauthorizedError"/> 401, <see cref="PreconditionFailedError"/> 412, <see cref="TooManyRequestsError"/>
/// 429, <see cref="ServiceUnavailableError"/> 503, an <see cref="AggregateError"/> of only validation errors 422, any
/// other <see cref="AggregateError"/> 409, <see cref="ConflictError"/> 409, an error the application mapped through
/// <see cref="HeadlessProblemDetailsOptions.MapError{TError}"/> its mapped status, and every other error 409. The
/// status is the returned <see cref="ProblemDetails.Status"/>.
/// </para>
/// <para>
/// The per-kind builders (<see cref="NotFound"/>, <see cref="Unauthorized"/>, <see cref="Forbidden"/>,
/// <see cref="Conflict"/>, <see cref="PreconditionFailed"/>, <see cref="Validation"/>, <see cref="TooManyRequests"/>,
/// <see cref="ServiceUnavailable"/>, <see cref="Mapped"/>) are also what the exception handler calls for the exception
/// of the same kind, so a returned error and a thrown exception that mean the same failure write the same body and
/// response headers.
/// </para>
/// </remarks>
internal static class ApiResultErrorProblemDetails
{
    public static ProblemDetails Create(
        ApiResultError error,
        IProblemDetailsCreator creator,
        HeadlessProblemDetailsOptions? mappings
    )
    {
        return Create(error, creator, mappings, out _, out _);
    }

    public static ProblemDetails Create(
        ApiResultError error,
        IProblemDetailsCreator creator,
        HeadlessProblemDetailsOptions? mappings,
        out int? retryAfterSeconds,
        out bool noStore
    )
    {
        retryAfterSeconds = null;
        noStore = false;

        switch (error)
        {
            case NotFoundError:
                return NotFound(creator);
            case ValidationError e:
                return Validation(creator, e.Errors);
            case ForbiddenError e:
                return Forbidden(creator, e.Error);
            case UnauthorizedError e:
                return Unauthorized(creator, e.Error);
            case PreconditionFailedError e:
                return PreconditionFailed(creator, e.Error);
            case TooManyRequestsError e:
                retryAfterSeconds = RetryAfterSeconds.From(e.RetryAfter);
                return TooManyRequests(creator, retryAfterSeconds.Value, e.Error, e.Limit, e.WindowSeconds);
            case ServiceUnavailableError e:
                noStore = true;
                retryAfterSeconds = e.RetryAfter is { } delay ? RetryAfterSeconds.From(delay) : null;
                return ServiceUnavailable(creator, retryAfterSeconds, e.Error);
            case AggregateError e when e.TryGetValidationErrors(out var validationErrors):
                return Validation(creator, validationErrors);
            case AggregateError e:
                return Conflict(creator, e.ToErrorDescriptors());
            case ConflictError e:
                return Conflict(creator, e.Errors);
            default:
                if (mappings?.TryGetStatusCode(error, out var statusCode) == true)
                {
                    return Mapped(creator, statusCode, error.ToErrorDescriptor());
                }

                return Conflict(creator, [error.ToErrorDescriptor()]);
        }
    }

    /// <summary>Applies the response headers (<c>Retry-After</c>, <c>Cache-Control: no-store</c>) a problem requires.</summary>
    public static void ApplyResponseHeaders(HttpResponse? response, int? retryAfterSeconds, bool noStore)
    {
        if (response?.HasStarted != false)
        {
            return;
        }

        if (retryAfterSeconds is { } seconds)
        {
            response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        }

        if (noStore)
        {
            response.Headers.CacheControl = "no-store";
        }
    }

    /// <summary>The application's mappings registered in <paramref name="services"/>, if any.</summary>
    public static HeadlessProblemDetailsOptions? GetMappings(IServiceProvider? services) =>
        services?.GetService<IOptions<HeadlessProblemDetailsOptions>>()?.Value;

    /// <summary>The 404 body for a missing entity, whether it was returned as an error or thrown.</summary>
    public static ProblemDetails NotFound(IProblemDetailsCreator creator) => creator.EntityNotFound();

    /// <summary>The 401 body; a carried reason becomes the <c>detail</c>.</summary>
    public static ProblemDetails Unauthorized(IProblemDetailsCreator creator, ErrorDescriptor? error) =>
        creator.Unauthorized(error: error);

    /// <summary>The 403 body; the reason becomes the <c>detail</c>.</summary>
    public static ProblemDetails Forbidden(IProblemDetailsCreator creator, ErrorDescriptor error) =>
        creator.Forbidden(error: error);

    /// <summary>The 412 body; defaults to <c>g:precondition_failed</c> when no descriptor was supplied.</summary>
    public static ProblemDetails PreconditionFailed(IProblemDetailsCreator creator, ErrorDescriptor? error = null) =>
        creator.PreconditionFailed(error: error ?? GeneralMessageDescriber.PreconditionFailed());

    /// <summary>The 429 body with <c>retryAfter</c> and optional descriptor/quota metadata.</summary>
    public static ProblemDetails TooManyRequests(
        IProblemDetailsCreator creator,
        int retryAfterSeconds,
        ErrorDescriptor? error = null,
        int? limit = null,
        int? windowSeconds = null
    ) => creator.TooManyRequests(retryAfterSeconds, error: error, limit: limit, windowSeconds: windowSeconds);

    /// <summary>The 503 body with optional <c>retryAfter</c> and descriptor.</summary>
    public static ProblemDetails ServiceUnavailable(
        IProblemDetailsCreator creator,
        int? retryAfterSeconds = null,
        ErrorDescriptor? error = null
    ) => creator.ServiceUnavailable(retryAfterSeconds: retryAfterSeconds, error: error);

    /// <summary>
    /// The body of a failure the application mapped to <paramref name="statusCode"/>: the standard fields, plus the
    /// descriptor and its localized description as the <c>detail</c> when there is one.
    /// </summary>
    public static ProblemDetails Mapped(IProblemDetailsCreator creator, int statusCode, ErrorDescriptor? error)
    {
        var problemDetails = new ProblemDetails { Status = statusCode };

        if (error is not null)
        {
            problemDetails.Extensions["error"] = error;
        }

        creator.Normalize(problemDetails);

        return problemDetails;
    }

    /// <summary>The 409 body listing every conflicting condition.</summary>
    public static ProblemDetails Conflict(
        IProblemDetailsCreator creator,
        IReadOnlyCollection<ErrorDescriptor> errors
    ) => creator.Conflict(errors);

    /// <summary>The 422 body listing every field error.</summary>
    public static ProblemDetails Validation(
        IProblemDetailsCreator creator,
        IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> errors
    ) => creator.UnprocessableEntity(errors);

    /// <summary>
    /// The status <see cref="Create(ApiResultError, IProblemDetailsCreator, HeadlessProblemDetailsOptions?)"/> gives
    /// <paramref name="error"/>, known without building the body, so a result can report its status before a request
    /// supplies the <see cref="IProblemDetailsCreator"/>.
    /// </summary>
    /// <returns>
    /// The status, or <see langword="null"/> for an error the framework does not know when
    /// <paramref name="mappings"/> is <see langword="null"/>: the application may map it, and only the request's
    /// services can say.
    /// </returns>
    public static int? GetStatusCode(ApiResultError error, HeadlessProblemDetailsOptions? mappings)
    {
        return error switch
        {
            NotFoundError => StatusCodes.Status404NotFound,
            ValidationError => StatusCodes.Status422UnprocessableEntity,
            ForbiddenError => StatusCodes.Status403Forbidden,
            UnauthorizedError => StatusCodes.Status401Unauthorized,
            PreconditionFailedError => StatusCodes.Status412PreconditionFailed,
            TooManyRequestsError => StatusCodes.Status429TooManyRequests,
            ServiceUnavailableError => StatusCodes.Status503ServiceUnavailable,
            AggregateError e when e.TryGetValidationErrors(out _) => StatusCodes.Status422UnprocessableEntity,
            AggregateError or ConflictError => StatusCodes.Status409Conflict,
            _ when mappings is null => null,
            _ when mappings.TryGetStatusCode(error, out var statusCode) => statusCode,
            _ => StatusCodes.Status409Conflict,
        };
    }
}
