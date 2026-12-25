// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// The one mapping from an <see cref="Error"/> to its problem-details response, shared by the Minimal API and
/// MVC result conversions, so the two never disagree on which status an error kind gets.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="NotFoundError"/> 404, <see cref="ValidationError"/> 422, <see cref="ForbiddenError"/> 403,
/// <see cref="UnauthorizedError"/> 401, <see cref="PreconditionFailedError"/> 412, <see cref="TooManyRequestsError"/>
/// 429, <see cref="ServiceUnavailableError"/> 503, <see cref="ConflictError"/> 409, a <see cref="CustomError"/> the
/// application mapped through <see cref="HeadlessProblemDetailsOptions.MapError{TError}"/> its mapped status, and every
/// other <see cref="CustomError"/> 409. The status is the returned <see cref="ProblemDetails.Status"/>.
/// </para>
/// <para>
/// The per-kind builders (<see cref="NotFound"/>, <see cref="Unauthorized"/>, <see cref="Forbidden"/>,
/// <see cref="Conflict"/>, <see cref="PreconditionFailed"/>, <see cref="Validation"/>, <see cref="TooManyRequests"/>,
/// <see cref="ServiceUnavailable"/>, <see cref="Mapped"/>) are also what the exception handler calls for the exception
/// of the same kind, so a returned error and a thrown exception that mean the same failure write the same body and
/// response headers.
/// </para>
/// </remarks>
internal static class ErrorProblemDetails
{
    public static ProblemDetails Create(
        Error error,
        IProblemDetailsCreator creator,
        HeadlessProblemDetailsOptions? mappings
    )
    {
        return Create(error, creator, mappings, out _, out _);
    }

    public static ProblemDetails Create(
        Error error,
        IProblemDetailsCreator creator,
        HeadlessProblemDetailsOptions? mappings,
        out int? retryAfterSeconds,
        out bool noStore
    )
    {
        retryAfterSeconds = error switch
        {
            TooManyRequestsError e => RetryAfterSeconds.From(e.RetryAfter),
            ServiceUnavailableError { RetryAfter: { } delay } => RetryAfterSeconds.From(delay),
            _ => null,
        };
        noStore = error is ServiceUnavailableError;

        return error switch
        {
            NotFoundError => NotFound(creator),
            ValidationError e => Validation(creator, _CamelizeFields(e.Errors)),
            ForbiddenError e => Forbidden(creator, e.Descriptor),
            UnauthorizedError e => Unauthorized(creator, e.Descriptor),
            PreconditionFailedError e => PreconditionFailed(creator, e.Descriptor),
            TooManyRequestsError e => TooManyRequests(
                creator,
                retryAfterSeconds!.Value,
                e.Descriptor,
                e.Limit,
                e.WindowSeconds
            ),
            ServiceUnavailableError e => ServiceUnavailable(creator, retryAfterSeconds, e.Descriptor),
            ConflictError e => Conflict(creator, e.Errors),
            CustomError e when mappings?.TryGetStatusCode(e, out var statusCode) == true => Mapped(
                creator,
                statusCode,
                e.ToErrorDescriptor()
            ),
            CustomError e => Conflict(creator, [e.ToErrorDescriptor()]),
        };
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
        creator.PreconditionFailed(error: error ?? GeneralErrors.PreconditionFailed());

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
        var problemDetails = new ProblemDetails { Status = statusCode, Title = _GetMappedTitle(statusCode) };

        if (error is not null)
        {
            problemDetails.Extensions["error"] = error;
        }

        creator.Normalize(problemDetails);

        // MVC names only the statuses in its ClientErrorMapping, so a 402 or 502 would lose the title and type every other
        // path writes. The constructor behind TypedResults.Problem fills what is still missing from ASP.NET Core's own list.
        return TypedResults.Problem(problemDetails).ProblemDetails;
    }

    // Clients branch on the title, so a mapped status carries the one the framework writes for that status. Normalize
    // titles the statuses not listed here, and would title a 404 endpoint-not-found, which says the route does not exist.
    private static string? _GetMappedTitle(int statusCode)
    {
        return statusCode switch
        {
            StatusCodes.Status400BadRequest => HeadlessProblemDetailsConstants.Titles.BadRequest,
            StatusCodes.Status401Unauthorized => HeadlessProblemDetailsConstants.Titles.Unauthorized,
            StatusCodes.Status403Forbidden => HeadlessProblemDetailsConstants.Titles.Forbidden,
            StatusCodes.Status404NotFound => HeadlessProblemDetailsConstants.Titles.EntityNotFound,
            StatusCodes.Status409Conflict => HeadlessProblemDetailsConstants.Titles.Conflict,
            StatusCodes.Status422UnprocessableEntity => HeadlessProblemDetailsConstants.Titles.UnprocessableEntity,
            StatusCodes.Status429TooManyRequests => HeadlessProblemDetailsConstants.Titles.TooManyRequests,
            StatusCodes.Status503ServiceUnavailable => HeadlessProblemDetailsConstants.Titles.ServiceUnavailable,
            _ => null,
        };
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
    /// The status <see cref="Create(Error, IProblemDetailsCreator, HeadlessProblemDetailsOptions?)"/> gives
    /// <paramref name="error"/>, known without building the body, so a result can report its status before a request
    /// supplies the <see cref="IProblemDetailsCreator"/>.
    /// </summary>
    /// <returns>
    /// The status, or <see langword="null"/> for a <see cref="CustomError"/>: the application may map it, and only the
    /// request's services can say.
    /// </returns>
    public static int? GetStatusCode(Error error)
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
            ConflictError => StatusCodes.Status409Conflict,
            CustomError => null,
        };
    }

    // A validator's failure carries a camelCase property path, so a key an endpoint wrote with nameof(...) answers under
    // the name the client already knows for that field.
    private static Dictionary<string, IReadOnlyList<ErrorDescriptor>> _CamelizeFields(
        IReadOnlyDictionary<string, IReadOnlyList<ErrorDescriptor>> errors
    )
    {
        var fields = new Dictionary<string, IReadOnlyList<ErrorDescriptor>>(errors.Count, StringComparer.Ordinal);

        foreach (var (field, descriptors) in errors)
        {
            var path = field.CamelizePropertyPath();
            fields[path] = fields.TryGetValue(path, out var sameField) ? [.. sameField, .. descriptors] : descriptors;
        }

        return fields;
    }
}
