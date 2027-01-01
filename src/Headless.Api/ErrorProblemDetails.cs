// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Api;

/// <summary>
/// The one mapping from an <see cref="Error"/> to its problem-details response. The Minimal API and MVC result
/// conversions call it for a returned error, and the exception handler calls it for the error an exception carries, so a
/// failure answers with the same status, body, and headers however it leaves the application.
/// </summary>
/// <remarks>
/// <see cref="InvalidRequestError"/> 400, <see cref="NotFoundError"/> 404, <see cref="ValidationError"/> 422, <see cref="ForbiddenError"/> 403,
/// <see cref="UnauthenticatedError"/> 401, <see cref="PreconditionFailedError"/> 412, <see cref="RateLimitedError"/>
/// 429, <see cref="UnavailableError"/> 503, and <see cref="ConflictError"/> 409. An application's own type answers as the
/// kind it derives from, unless the application mapped it through
/// <see cref="HeadlessProblemDetailsOptions.MapError{TError}"/>. The status is the returned
/// <see cref="ProblemDetails.Status"/>.
/// </remarks>
internal static class ErrorProblemDetails
{
    private static readonly RateLimitedError _StandardRateLimit = Error.RateLimited(TimeSpan.FromSeconds(1));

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
            RateLimitedError e => RetryAfterSeconds.From(e.RetryAfter),
            UnavailableError { RetryAfter: { } delay } => RetryAfterSeconds.From(delay),
            _ => null,
        };
        noStore = error is UnavailableError;

        if (mappings?.TryGetStatusCode(error, out var statusCode) == true)
        {
            return Mapped(creator, statusCode, error);
        }

        return error switch
        {
            InvalidRequestError e => creator.BadRequest(error: _OwnReason(e, Error.InvalidRequest())),
            NotFoundError e => creator.EntityNotFound(error: e),
            ValidationError e => creator.UnprocessableEntity(_GetFields(e)),
            ForbiddenError e => creator.Forbidden(error: e),
            UnauthenticatedError e => creator.Unauthorized(error: _OwnReason(e, Error.Unauthenticated())),
            PreconditionFailedError e => creator.PreconditionFailed(error: _OwnReason(e, Error.PreconditionFailed())),
            RateLimitedError e => creator.TooManyRequests(
                retryAfterSeconds!.Value,
                error: _OwnReason(e, _StandardRateLimit),
                limit: e.Limit,
                windowSeconds: e.WindowSeconds
            ),
            UnavailableError e => creator.ServiceUnavailable(
                retryAfterSeconds: retryAfterSeconds,
                error: _OwnReason(e, Error.Unavailable())
            ),
            ConflictError e => creator.Conflict(error: e),
        };
    }

    // The parameterless factories on Error carry an English sentence that says no more than the status does. Leaving it
    // out makes the creator write the same code with its text for the status in the language of the request.
    private static Error? _OwnReason(Error error, Error standard)
    {
        return
            error.Params is null
            && string.Equals(error.Code, standard.Code, StringComparison.Ordinal)
            && string.Equals(error.Message, standard.Message, StringComparison.Ordinal)
            ? null
            : error;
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

    /// <summary>
    /// The body of a failure the application mapped to <paramref name="statusCode"/>: the standard fields, plus the
    /// error and its localized message as the <c>detail</c> when there is one.
    /// </summary>
    public static ProblemDetails Mapped(IProblemDetailsCreator creator, int statusCode, Error? error)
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

    /// <summary>
    /// The status <see cref="Create(Error, IProblemDetailsCreator, HeadlessProblemDetailsOptions?)"/> gives
    /// <paramref name="error"/>, known without building the body, so a result can report its status before a request
    /// supplies the <see cref="IProblemDetailsCreator"/>.
    /// </summary>
    /// <returns>
    /// The status, or <see langword="null"/> for an application's own error type: the application may map it, and only
    /// the request's services can say.
    /// </returns>
    public static int? GetStatusCode(Error error)
    {
        if (!HeadlessProblemDetailsOptions.IsFrameworkKind(error.GetType()))
        {
            return null;
        }

        return error switch
        {
            InvalidRequestError => StatusCodes.Status400BadRequest,
            NotFoundError => StatusCodes.Status404NotFound,
            ValidationError => StatusCodes.Status422UnprocessableEntity,
            ForbiddenError => StatusCodes.Status403Forbidden,
            UnauthenticatedError => StatusCodes.Status401Unauthorized,
            PreconditionFailedError => StatusCodes.Status412PreconditionFailed,
            RateLimitedError => StatusCodes.Status429TooManyRequests,
            UnavailableError => StatusCodes.Status503ServiceUnavailable,
            ConflictError => StatusCodes.Status409Conflict,
        };
    }

    /// <summary>The status of an error of <paramref name="kind"/>, for a caller that has the code and no error.</summary>
    /// <returns>The status, or <see langword="null"/> for a kind this version does not know.</returns>
    public static int? GetStatusCode(ResourceCatalogErrorKind kind)
    {
        return kind switch
        {
            ResourceCatalogErrorKind.InvalidRequest => StatusCodes.Status400BadRequest,
            ResourceCatalogErrorKind.Validation => StatusCodes.Status422UnprocessableEntity,
            ResourceCatalogErrorKind.Unauthenticated => StatusCodes.Status401Unauthorized,
            ResourceCatalogErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            ResourceCatalogErrorKind.NotFound => StatusCodes.Status404NotFound,
            ResourceCatalogErrorKind.Conflict => StatusCodes.Status409Conflict,
            ResourceCatalogErrorKind.PreconditionFailed => StatusCodes.Status412PreconditionFailed,
            ResourceCatalogErrorKind.RateLimited => StatusCodes.Status429TooManyRequests,
            ResourceCatalogErrorKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
            _ => null,
        };
    }

    // A validator's failure carries a camelCase property path, so a key an endpoint wrote with nameof(...) answers under
    // the name the client already knows for that field. A rule returned without its field has no name to answer under:
    // the empty key keeps its code in the body instead of dropping it, and HF3007 reports the code that returned it.
    private static Dictionary<string, IReadOnlyList<ValidationError>> _GetFields(ValidationError error)
    {
        if (error.Errors.Count == 0)
        {
            return new Dictionary<string, IReadOnlyList<ValidationError>>(StringComparer.Ordinal) { [""] = [error] };
        }

        var fields = new Dictionary<string, IReadOnlyList<ValidationError>>(error.Errors.Count, StringComparer.Ordinal);

        foreach (var (field, rules) in error.Errors)
        {
            var path = field.CamelizePropertyPath();
            fields[path] = fields.TryGetValue(path, out var sameField) ? [.. sameField, .. rules] : rules;
        }

        return fields;
    }
}
