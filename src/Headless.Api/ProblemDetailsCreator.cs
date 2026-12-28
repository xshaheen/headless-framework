// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Api.Resources;
using Headless.Checks;
using Headless.Context;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Headless.Api;

internal sealed class ProblemDetailsCreator(
    TimeProvider timeProvider,
    IBuildInformationAccessor buildInformationAccessor,
    IHttpContextAccessor httpContextAccessor,
    IOptions<ApiBehaviorOptions> apiOptionsAccessor,
    IErrorDescriptionLocalizer errorDescriptionLocalizer
) : IProblemDetailsCreator
{
    public ProblemDetails EndpointNotFound(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status404NotFound,
            HeadlessProblemDetailsConstants.Titles.EndpointNotFound,
            detail,
            _EndpointNotFoundDetail,
            error
        );
    }

    public ProblemDetails EntityNotFound(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status404NotFound,
            HeadlessProblemDetailsConstants.Titles.EntityNotFound,
            detail,
            static () => ApiMessagesText.Problem.EntityNotFound(),
            error
        );
    }

    public ProblemDetails BadRequest(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status400BadRequest,
            HeadlessProblemDetailsConstants.Titles.BadRequest,
            detail,
            static () => ApiMessagesText.Problem.BadRequest(),
            error
        );
    }

    public ProblemDetails UnprocessableEntity(IReadOnlyDictionary<string, IReadOnlyList<ValidationError>> errors)
    {
        var problemDetails = new ProblemDetails
        {
            Title = HeadlessProblemDetailsConstants.Titles.UnprocessableEntity,
            Status = StatusCodes.Status422UnprocessableEntity,
            Detail = ApiMessagesText.Problem.UnprocessableEntity(),
            Extensions = { ["errors"] = errors },
        };

        _Normalize(problemDetails);

        return problemDetails;
    }

    public ProblemDetails Conflict(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status409Conflict,
            HeadlessProblemDetailsConstants.Titles.Conflict,
            detail,
            static () => ApiMessagesText.Problem.Conflict(),
            error
        );
    }

    public ProblemDetails Forbidden(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status403Forbidden,
            HeadlessProblemDetailsConstants.Titles.Forbidden,
            detail,
            static () => ApiMessagesText.Problem.Forbidden(),
            error
        );
    }

    public ProblemDetails Unauthorized(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status401Unauthorized,
            HeadlessProblemDetailsConstants.Titles.Unauthorized,
            detail,
            static () => ApiMessagesText.Problem.Unauthorized(),
            error
        );
    }

    public ProblemDetails RequestTimeout(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status408RequestTimeout,
            HeadlessProblemDetailsConstants.Titles.RequestTimeout,
            detail,
            static () => ApiMessagesText.Problem.RequestTimeout(),
            error
        );
    }

    public ProblemDetails PreconditionFailed(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status412PreconditionFailed,
            HeadlessProblemDetailsConstants.Titles.PreconditionFailed,
            detail,
            static () => ApiMessagesText.General.PreconditionFailed(),
            error
        );
    }

    public ProblemDetails PreconditionRequired(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status428PreconditionRequired,
            HeadlessProblemDetailsConstants.Titles.PreconditionRequired,
            detail,
            static () => ApiMessagesText.Problem.PreconditionRequired(),
            error
        );
    }

    public ProblemDetails NotImplemented(string? detail = null, Error? error = null)
    {
        return _CreateSingleError(
            StatusCodes.Status501NotImplemented,
            HeadlessProblemDetailsConstants.Titles.NotImplemented,
            detail,
            static () => ApiMessagesText.Problem.NotImplemented(),
            error
        );
    }

    public ProblemDetails TooManyRequests(
        int retryAfterSeconds,
        string? detail = null,
        Error? error = null,
        int? limit = null,
        int? windowSeconds = null
    )
    {
        Argument.IsPositive(limit);
        Argument.IsPositive(windowSeconds);

        var problemDetails = new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = HeadlessProblemDetailsConstants.Titles.TooManyRequests,
            Detail = detail,
            Extensions = { ["retryAfter"] = retryAfterSeconds },
        };

        if (limit.HasValue)
        {
            problemDetails.Extensions["limit"] = limit.Value;
        }

        if (windowSeconds.HasValue)
        {
            problemDetails.Extensions["windowSeconds"] = windowSeconds.Value;
        }

        return _FinishSingleError(problemDetails, error, static () => ApiMessagesText.Problem.TooManyRequests());
    }

    public ProblemDetails ServiceUnavailable(int? retryAfterSeconds = null, string? detail = null, Error? error = null)
    {
        var problemDetails = new ProblemDetails
        {
            Status = StatusCodes.Status503ServiceUnavailable,
            Title = HeadlessProblemDetailsConstants.Titles.ServiceUnavailable,
            Detail = detail,
        };

        // Only stamped when the caller knows a duration. An invented retryAfter would have clients
        // synchronize their retries on a value the server never promised.
        if (retryAfterSeconds.HasValue)
        {
            problemDetails.Extensions["retryAfter"] = retryAfterSeconds.Value;
        }

        return _FinishSingleError(problemDetails, error, static () => ApiMessagesText.Problem.ServiceUnavailable());
    }

    public void Normalize(ProblemDetails problemDetails)
    {
        Argument.IsNotNull(problemDetails);

        _WriteErrors(problemDetails);

        // The caller left Detail unset, so it carries the message of the one error before the status's generic text.
        if (
            problemDetails.Detail is null
            && problemDetails.Extensions.TryGetValue("error", out var carried)
            && carried is ProblemDetailsError carriedError
        )
        {
            problemDetails.Detail = carriedError.Message;
        }

        switch (problemDetails.Status)
        {
            case 500:
                problemDetails.Title = HeadlessProblemDetailsConstants.Titles.InternalError;
                problemDetails.Detail ??= ApiMessagesText.Problem.InternalError();

                break;
            case 404 when !_IsEntityNotFound(problemDetails):
                problemDetails.Title = HeadlessProblemDetailsConstants.Titles.EndpointNotFound;
                problemDetails.Detail ??= _EndpointNotFoundDetail();

                break;
            // Backfilled from the framework's own constants before the ClientErrorMapping lookup below, so
            // empty-body responses written by RequestTimeoutsMiddleware (408), precondition checks (412/428),
            // a body over a size limit (413), or any middleware that just sets the status code (501) have the
            // same shape with MVC registered as without it: MVC's mapping also names 408, 412, and 413, in
            // ASP.NET Core's wording. Detail is also filled, which ClientErrorMapping cannot carry.
            case 408:
                problemDetails.Title ??= HeadlessProblemDetailsConstants.Titles.RequestTimeout;
                problemDetails.Type ??= HeadlessProblemDetailsConstants.Types.RequestTimeout;
                problemDetails.Detail ??= ApiMessagesText.Problem.RequestTimeout();

                break;
            case 412:
                problemDetails.Title ??= HeadlessProblemDetailsConstants.Titles.PreconditionFailed;
                problemDetails.Type ??= HeadlessProblemDetailsConstants.Types.PreconditionFailed;
                problemDetails.Detail ??= ApiMessagesText.General.PreconditionFailed();

                break;
            case 413:
                problemDetails.Title ??= HeadlessProblemDetailsConstants.Titles.PayloadTooLarge;
                problemDetails.Type ??= HeadlessProblemDetailsConstants.Types.PayloadTooLarge;
                problemDetails.Detail ??= ApiMessagesText.Problem.PayloadTooLarge();

                break;
            case 428:
                problemDetails.Title ??= HeadlessProblemDetailsConstants.Titles.PreconditionRequired;
                problemDetails.Type ??= HeadlessProblemDetailsConstants.Types.PreconditionRequired;
                problemDetails.Detail ??= ApiMessagesText.Problem.PreconditionRequired();

                break;
            case 501:
                problemDetails.Title ??= HeadlessProblemDetailsConstants.Titles.NotImplemented;
                problemDetails.Type ??= HeadlessProblemDetailsConstants.Types.NotImplemented;
                problemDetails.Detail ??= ApiMessagesText.Problem.NotImplemented();

                break;
        }

        // Every other status takes MVC's title and link when it maps one; the statuses above already chose theirs.
        if (
            problemDetails.Status.HasValue
            && apiOptionsAccessor.Value.ClientErrorMapping.TryGetValue(
                problemDetails.Status.Value,
                out var clientErrorData
            )
        )
        {
            problemDetails.Title ??= clientErrorData.Title;
            problemDetails.Type ??= clientErrorData.Link;
        }

        if (!problemDetails.Extensions.ContainsKey("traceId"))
        {
            problemDetails.Extensions["traceId"] = Activity.Current?.Id
                ?? httpContextAccessor.HttpContext?.TraceIdentifier;
        }

        if (!problemDetails.Extensions.ContainsKey("buildNumber"))
        {
            problemDetails.Extensions["buildNumber"] = buildInformationAccessor.GetVersion();
        }

        if (!problemDetails.Extensions.ContainsKey("commitNumber"))
        {
            problemDetails.Extensions["commitNumber"] = buildInformationAccessor.GetCommitNumber();
        }

        if (!problemDetails.Extensions.ContainsKey("timestamp"))
        {
            problemDetails.Extensions["timestamp"] = timeProvider.GetUtcNow().ToString("O");
        }

        if (httpContextAccessor.HttpContext is not null)
        {
            problemDetails.Instance = httpContextAccessor.HttpContext.Request.Path.Value ?? "";
        }
    }

    private ProblemDetails _CreateSingleError(
        int status,
        string title,
        string? detail,
        Func<string> defaultDetail,
        Error? error
    )
    {
        var problemDetails = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail,
        };

        return _FinishSingleError(problemDetails, error, defaultDetail);
    }

    private ProblemDetails _FinishSingleError(ProblemDetails problemDetails, Error? error, Func<string> defaultDetail)
    {
        _SetError(problemDetails, error);
        _Normalize(problemDetails);
        problemDetails.Detail ??= defaultDetail();

        return problemDetails;
    }

    private void _Normalize(ProblemDetails problemDetails)
    {
        Normalize(problemDetails);
    }

    private string _EndpointNotFoundDetail()
    {
        return ApiMessagesText.Problem.EndpointNotFound(httpContextAccessor.HttpContext?.Request.Path.Value ?? "");
    }

    // Runs in Normalize, not in each factory, so an error a caller stamps on its own ProblemDetails before normalizing
    // (middleware, filters) is localized and written in the same shape as the factories' output. A second call finds
    // only ProblemDetailsError values and changes nothing.
    private void _WriteErrors(ProblemDetails problemDetails)
    {
        var extensions = problemDetails.Extensions;

        if (extensions.TryGetValue("errors", out var many))
        {
            if (many is IReadOnlyDictionary<string, IReadOnlyList<ValidationError>> fields)
            {
                extensions["errors"] = fields.ToDictionary(
                    field => field.Key,
                    IReadOnlyList<ProblemDetailsError> (field) => [.. field.Value.Select(_ToWire)],
                    StringComparer.Ordinal
                );
            }
        }
        // ASP.NET Core's own validation problem holds its errors in a property, and they already say what is wrong.
        else if (
            problemDetails is not HttpValidationProblemDetails
            && !extensions.ContainsKey("error")
            && _CreateDefaultError(problemDetails) is { } defaultError
        )
        {
            extensions["error"] = defaultError;
        }

        if (extensions.TryGetValue("error", out var single) && single is Error error)
        {
            extensions["error"] = _ToWire(error);
        }
    }

    // A status an error kind answers with always carries an error, so a client reads the code in one place whether or
    // not the failure named its own. The other statuses have no default code to give. Only the framework's own text goes
    // to the localizer: an application that translates g:conflict must not replace the detail a caller wrote.
    private ProblemDetailsError? _CreateDefaultError(ProblemDetails problemDetails)
    {
        Error? standard = problemDetails.Status switch
        {
            StatusCodes.Status400BadRequest => new InvalidRequestError(
                CommonErrorCodes.InvalidRequest,
                ApiMessagesText.Problem.BadRequest()
            ),
            StatusCodes.Status401Unauthorized => new UnauthenticatedError(
                CommonErrorCodes.Unauthenticated,
                ApiMessagesText.Problem.Unauthorized()
            ),
            StatusCodes.Status403Forbidden => new ForbiddenError(
                CommonErrorCodes.Forbidden,
                ApiMessagesText.Problem.Forbidden()
            ),
            StatusCodes.Status404NotFound => new NotFoundError(
                CommonErrorCodes.NotFound,
                _IsEntityNotFound(problemDetails) ? ApiMessagesText.Problem.EntityNotFound() : _EndpointNotFoundDetail()
            ),
            StatusCodes.Status409Conflict => new ConflictError(
                CommonErrorCodes.Conflict,
                ApiMessagesText.Problem.Conflict()
            ),
            StatusCodes.Status412PreconditionFailed => new PreconditionFailedError(
                CommonErrorCodes.PreconditionFailed,
                ApiMessagesText.General.PreconditionFailed()
            ),
            // The wait is already on the problem as retryAfter; only the code and message are read from here.
            StatusCodes.Status429TooManyRequests => new RateLimitedError(
                CommonErrorCodes.RateLimited,
                ApiMessagesText.Problem.TooManyRequests(),
                TimeSpan.Zero
            ),
            StatusCodes.Status503ServiceUnavailable => new UnavailableError(
                CommonErrorCodes.Unavailable,
                ApiMessagesText.Problem.ServiceUnavailable()
            ),
            _ => null,
        };

        if (standard is null)
        {
            return null;
        }

        return problemDetails.Detail is { } detail
            ? new ProblemDetailsError { Code = standard.Code, Message = detail }
            : _ToWire(standard);
    }

    private static bool _IsEntityNotFound(ProblemDetails problemDetails)
    {
        return string.Equals(
            problemDetails.Title,
            HeadlessProblemDetailsConstants.Titles.EntityNotFound,
            StringComparison.Ordinal
        );
    }

    private ProblemDetailsError _ToWire(Error error)
    {
        var wire = ProblemDetailsError.From(error);

        return errorDescriptionLocalizer.Localize(error) is { } message ? wire with { Message = message } : wire;
    }

    private static void _SetError(ProblemDetails problemDetails, Error? error)
    {
        if (error is not null)
        {
            problemDetails.Extensions["error"] = error;
        }
    }
}
