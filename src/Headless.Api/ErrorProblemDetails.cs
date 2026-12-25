// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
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
/// <see cref="NotFoundError"/> 404, <see cref="ValidationError"/> 422, <see cref="ForbiddenError"/> 403,
/// <see cref="UnauthorizedError"/> 401, <see cref="PreconditionFailedError"/> 412, <see cref="TooManyRequestsError"/>
/// 429, <see cref="ServiceUnavailableError"/> 503, <see cref="ConflictError"/> 409, a <see cref="CustomError"/> the
/// application mapped through <see cref="HeadlessProblemDetailsOptions.MapError{TError}"/> its mapped status, and every
/// other <see cref="CustomError"/> 409. The status is the returned <see cref="ProblemDetails.Status"/>.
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
            NotFoundError => creator.EntityNotFound(),
            ValidationError e => creator.UnprocessableEntity(_CamelizeFields(e.Errors)),
            ForbiddenError e => creator.Forbidden(error: e.Descriptor),
            UnauthorizedError e => creator.Unauthorized(error: e.Descriptor),
            PreconditionFailedError e => creator.PreconditionFailed(
                error: e.Descriptor ?? GeneralErrors.PreconditionFailed()
            ),
            TooManyRequestsError e => creator.TooManyRequests(
                retryAfterSeconds!.Value,
                error: e.Descriptor,
                limit: e.Limit,
                windowSeconds: e.WindowSeconds
            ),
            ServiceUnavailableError e => creator.ServiceUnavailable(
                retryAfterSeconds: retryAfterSeconds,
                error: e.Descriptor
            ),
            ConflictError e => creator.Conflict(e.Errors),
            CustomError e when mappings?.TryGetStatusCode(e, out var statusCode) == true => Mapped(
                creator,
                statusCode,
                e.ToErrorDescriptor()
            ),
            CustomError e => creator.Conflict([e.ToErrorDescriptor()]),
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
