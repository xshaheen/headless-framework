// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using FluentValidation;
using Headless.Api.Resources;
using Headless.Http;
using Headless.Logging;
using Headless.MultiTenancy;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Headless.Api;

/// <summary>
/// Maps framework-known exceptions to normalized ProblemDetails responses through ASP.NET Core's
/// <see cref="IExceptionHandler"/> pipeline. Replaces the per-package <c>MvcApiExceptionFilter</c>
/// and <c>MinimalApiExceptionFilter</c>.
/// </summary>
/// <remarks>
/// <para>
/// Covers any unhandled exception that bubbles to ASP.NET Core's exception-handler middleware —
/// typically MVC actions and Minimal-API endpoints. Middleware running before
/// <c>UseExceptionHandler</c>, hosted/background services, and SignalR hubs need their own catch
/// sites.
/// </para>
/// <para>
/// Information-disclosure invariant: response bodies surface only the framework-owned fields
/// produced by <see cref="IProblemDetailsCreator"/> plus the standard normalized extensions.
/// Exception messages, <see cref="Exception.Data"/>, and inner-exception content are NOT
/// surfaced — they belong in server logs.
/// </para>
/// </remarks>
internal sealed partial class HeadlessApiExceptionHandler(
    IOptions<JsonOptions> jsonOptions,
    IProblemDetailsService problemDetailsService,
    IProblemDetailsCreator problemDetailsCreator,
    IOptions<HeadlessProblemDetailsOptions> problemMappings,
    ILogger<HeadlessApiExceptionHandler> logger,
    IEnumerable<ILogPathRedactor> pathRedactors
) : IExceptionHandler
{
    // A path that carries a credential, such as a signed URL's token, is logged with the credential replaced.
    private readonly ILogPathRedactor[] _pathRedactors = [.. pathRedactors];

    // Bounds the walk from the EF exception to the provider exception; the provider error sits one or two levels down.
    private const int _MaxProviderExceptionDepth = 5;

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken
    )
    {
        // The exception has unwound past any request localization, so the descriptors and the default detail
        // below would otherwise resolve under the server culture.
        using var cultureScope = RequestCultureScope.Enter(httpContext);

        ProblemDetails? problemDetails;
        int statusCode;
        int? retryAfterSeconds = null;
        var noStore = false;
        // A request the server could not read is the client's fault whatever it accepts, so its status survives a
        // client that takes no JSON instead of becoming the host's 500.
        var unreadableRequest = false;

        try
        {
            switch (exception)
            {
                // Cancellation handled first. Only treat OCE as client-cancelled when RequestAborted
                // signaled (matches the contract a per-pipeline RequestCanceled middleware would have
                // applied). Server-side cancellations and library-thrown OCE fall through to default.
                case not null when _IsCancellationException(exception):
                    if (!httpContext.RequestAborted.IsCancellationRequested)
                    {
                        return false;
                    }

                    if (httpContext.Response.HasStarted)
                    {
                        _LogResponseAlreadyStarted(logger, exception.GetType().Name);
                        return false;
                    }

                    httpContext.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
                    httpContext
                        .Features.Get<IHttpActivityFeature>()
                        ?.Activity?.AddEvent(new ActivityEvent("Client cancelled the request"));
                    _LogRequestCanceled(logger);
                    return true;

                case MissingTenantContextException missingTenant:
                    _LogMissingTenantContext(
                        logger,
                        missingTenant,
                        missingTenant.GetType().Name,
                        _LoggablePath(httpContext)
                    );
                    if (httpContext.Features.Get<HeadlessTenancyResolutionApplied>() is null)
                    {
                        _LogTenantResolutionMiddlewareMissing(logger, _LoggablePath(httpContext));
                    }

                    var tenantRequired = TenancyErrors.TenantRequired();
                    problemDetails = problemDetailsCreator.Forbidden(
                        detail: tenantRequired.Description,
                        error: tenantRequired
                    );
                    statusCode = StatusCodes.Status403Forbidden;
                    break;

                // The failures an endpoint can also return as an Error build their body through the same
                // per-kind builder the result conversion uses, so a thrown failure and a returned one look alike.
                case UnauthorizedException unauthorized:
                    problemDetails = ErrorProblemDetails.Unauthorized(problemDetailsCreator, unauthorized.Error);
                    statusCode = StatusCodes.Status401Unauthorized;
                    break;

                case ForbiddenException forbidden:
                    problemDetails = ErrorProblemDetails.Forbidden(problemDetailsCreator, forbidden.Error);
                    statusCode = StatusCodes.Status403Forbidden;
                    break;

                // A stale versioned write on an endpoint whose If-Match check accepted the request's tag failed that
                // precondition (412, matching DbUpdateConcurrencyException). Without an accepted If-Match tag (for
                // example when the version arrived in the body) it stays a 409 carrying the module's descriptors.
                case VersionMismatchException versionMismatch:
                    if (_SentIfMatchTag(httpContext))
                    {
                        problemDetails = PreconditionProblems.Failed(problemDetailsCreator);
                        statusCode = StatusCodes.Status412PreconditionFailed;
                        break;
                    }

                    problemDetails = ErrorProblemDetails.Conflict(problemDetailsCreator, versionMismatch.Errors);
                    statusCode = StatusCodes.Status409Conflict;
                    break;

                case ConflictException conflict:
                    problemDetails = ErrorProblemDetails.Conflict(problemDetailsCreator, conflict.Errors);
                    statusCode = StatusCodes.Status409Conflict;
                    break;

                case TooManyRequestsException tooManyRequests:
                    retryAfterSeconds = RetryAfterSeconds.From(tooManyRequests.RetryAfter);
                    problemDetails = ErrorProblemDetails.TooManyRequests(
                        problemDetailsCreator,
                        retryAfterSeconds.Value,
                        error: tooManyRequests.Error,
                        limit: tooManyRequests.Limit,
                        windowSeconds: tooManyRequests.WindowSeconds
                    );
                    statusCode = StatusCodes.Status429TooManyRequests;
                    break;

                // A required version read (IIfMatchContext.GetRequiredEntityTag) on a request that sent no If-Match
                // tag answers the same 428 the If-Match filters write before a handler runs.
                case IfMatchRequiredException:
                    problemDetails = PreconditionProblems.Required(problemDetailsCreator);
                    statusCode = StatusCodes.Status428PreconditionRequired;
                    break;

                // A typed version read (IIfMatchContext.GetRequiredUInt32) on a tag that does not decode as that
                // version answers the same 400 an IfMatchValidator rejection writes before a handler runs.
                case IfMatchInvalidException:
                    problemDetails = PreconditionProblems.Unsupported(problemDetailsCreator);
                    statusCode = StatusCodes.Status400BadRequest;
                    break;

                // A precondition the request carried evaluated to false, such as If-None-Match: * on a create-only
                // write whose resource already exists. Only the handler knows the resource exists, so it throws.
                case PreconditionFailedException:
                    problemDetails = PreconditionProblems.Failed(problemDetailsCreator);
                    statusCode = StatusCodes.Status412PreconditionFailed;
                    break;

                case ValidationException validation:
                    problemDetails = ErrorProblemDetails.Validation(
                        problemDetailsCreator,
                        validation.Errors.ToErrorDescriptors()
                    );
                    statusCode = StatusCodes.Status422UnprocessableEntity;
                    break;

                case EntityNotFoundException:
                    problemDetails = ErrorProblemDetails.NotFound(problemDetailsCreator);
                    statusCode = StatusCodes.Status404NotFound;
                    break;

                // An operation named a tenant other than the caller's. 403, like a missing tenant: the caller may not
                // act here as it is; neither tenant id reaches the response.
                case TenantMismatchException:
                    var tenantMismatch = TenancyErrors.TenantMismatch();
                    problemDetails = problemDetailsCreator.Forbidden(
                        detail: tenantMismatch.Description,
                        error: tenantMismatch
                    );
                    statusCode = StatusCodes.Status403Forbidden;
                    break;

                case CrossTenantWriteException:
                    _LogCrossTenantWriteException(logger, exception);
                    problemDetails = problemDetailsCreator.Conflict([TenancyErrors.CrossTenantWrite()]);
                    statusCode = StatusCodes.Status409Conflict;
                    break;

                // EF Core's DbUpdateConcurrencyException matched by full type name (walking the
                // inheritance chain) to avoid a hard EF Core dependency in Headless.Api while
                // accepting subclasses defined by consumers. Trade-offs vs. simple-name match:
                // false positives from unrelated user types named DbUpdateConcurrencyException
                // are eliminated; future EF Core type renames (rare; would be caught by tests) will
                // silently stop being mapped — accepted because consumer namespace collisions are
                // the more common real-world risk.
                case not null when _IsDbUpdateConcurrencyException(exception):
                    _LogDbConcurrencyException(logger, exception);

                    // A request that sent an If-Match tag guarded the write with a precondition, so a stale tag is that
                    // precondition evaluating to false: 412, as RFC 9110 says. Without one it is a plain conflict.
                    // Npgsql's EF Core provider also reports a deadlock or a serialization failure with this type. The
                    // database rolled that write back without judging the tag, which may still be current, so a 412
                    // would send the client to fetch a version it already has.
                    if (_SentIfMatchTag(httpContext) && !_IsTransactionConflict(exception))
                    {
                        problemDetails = PreconditionProblems.Failed(problemDetailsCreator);
                        statusCode = StatusCodes.Status412PreconditionFailed;
                        break;
                    }

                    problemDetails = problemDetailsCreator.Conflict([GeneralErrors.ConcurrencyFailure()]);
                    statusCode = StatusCodes.Status409Conflict;
                    break;

                // EF Core's DbUpdateException is matched by full type name for the same reason as the
                // concurrency case above. A unique-constraint violation is a conflict with existing data
                // (typically two requests racing past an existence check), not a server fault. Only the
                // provider exception type and SQLSTATE are logged: SQL Server's message carries the duplicate
                // value itself ("The duplicate key value is (...)"), which is often an email or phone number.
                case not null when _IsUniqueConstraintViolation(exception, out var dbException):
                    _LogUniqueConstraintViolation(logger, dbException.GetType().Name, dbException.SqlState);
                    problemDetails = problemDetailsCreator.Conflict([GeneralErrors.UniqueViolation()]);
                    statusCode = StatusCodes.Status409Conflict;
                    break;

                // A lock wait that ran out is contention on the server, not a slow client (408): another operation
                // still holds the resource, and the same request can succeed once it finishes. No Retry-After: the
                // exception knows nothing about when the holder will finish, and an invented value would have clients
                // synchronize their retries on it.
                case not null when _IsLockAcquisitionTimeout(exception):
                    _LogLockAcquisitionTimeout(logger, exception);
                    problemDetails = problemDetailsCreator.ServiceUnavailable(error: GeneralErrors.ResourceBusy());
                    statusCode = StatusCodes.Status503ServiceUnavailable;
                    break;

                // A dependency the request needs could not answer. no-store keeps a cache in front of the app from
                // serving the outage to the next client after the dependency has recovered.
                case ServiceUnavailableException unavailable:
                    _LogServiceUnavailable(logger, exception);
                    retryAfterSeconds = unavailable.RetryAfter is { } delay ? RetryAfterSeconds.From(delay) : null;
                    problemDetails = ErrorProblemDetails.ServiceUnavailable(
                        problemDetailsCreator,
                        retryAfterSeconds,
                        unavailable.Error
                    );
                    statusCode = StatusCodes.Status503ServiceUnavailable;
                    noStore = true;
                    break;

                // An error kind without an exception of its own, thrown through GetValueOrThrow() or ToException().
                case ErrorException thrown:
                    problemDetails = ErrorProblemDetails.Create(
                        thrown.Error,
                        problemDetailsCreator,
                        problemMappings.Value,
                        out retryAfterSeconds,
                        out noStore
                    );
                    statusCode = problemDetails.Status!.Value;
                    break;

                // A TimeoutException is the server's own wait running out (a cache factory, Redis, a database command),
                // never a client that was slow to send its request, so it is a server fault: 408 would tell clients,
                // and browsers on a reused connection without asking anyone, to resend a request whose writes may
                // already have committed. Like the lock wait above, no Retry-After: nothing says when the dependency
                // recovers. The 408 that ASP.NET Core's request-timeout middleware writes is not an exception.
                case TimeoutException:
                    _LogRequestTimeoutException(logger, exception);
                    problemDetails = problemDetailsCreator.ServiceUnavailable();
                    statusCode = StatusCodes.Status503ServiceUnavailable;
                    break;

                case NotImplementedException:
                    problemDetails = problemDetailsCreator.NotImplemented();
                    statusCode = StatusCodes.Status501NotImplemented;
                    break;

                // A request the server could not read: a body that does not bind (malformed JSON, a missing required
                // member), an unsupported content type, or a body over the size limit. Minimal APIs throw it when
                // ThrowOnBadRequest is set, which UseHeadless turns on with its exception handler; without this case it
                // surfaced as a 500. The exception carries the status (413, 415, and so on), and Normalize fills that
                // status's shape. A form over its limits arrives as a 400 wrapping the form reader's error; the body was too
                // large, not malformed, so it gets the 413 the limit means.
                case BadHttpRequestException badRequest:
                    statusCode = FormLimitExceeded.Is(badRequest.InnerException)
                        ? StatusCodes.Status413PayloadTooLarge
                        : badRequest.StatusCode;
                    // The reason (the parameter that failed to bind, the JSON parser's position) goes only to the log:
                    // the body keeps exception text out. ASP.NET Core records nothing for an exception an
                    // IExceptionHandler handled, so without this the reason is lost.
                    _LogBadHttpRequest(logger, badRequest, statusCode);
                    unreadableRequest = true;
                    problemDetails =
                        statusCode == StatusCodes.Status400BadRequest
                            ? problemDetailsCreator.BadRequest()
                            : _CreateNormalized(statusCode);
                    break;

                // Middleware or a handler that reads the form itself gets the form reader's error unwrapped, or the
                // buffering stream's IOException for a buffered form. Only those errors are matched: an
                // InvalidDataException or IOException the application throws, or a dropped connection, stays its own.
                case not null when FormLimitExceeded.Is(exception):
                    _LogBadHttpRequest(logger, exception, StatusCodes.Status413PayloadTooLarge);
                    statusCode = StatusCodes.Status413PayloadTooLarge;
                    unreadableRequest = true;
                    problemDetails = _CreateNormalized(statusCode);
                    break;

                // The same reader refusing a form it could not parse: the client's fault, so the 400 an MVC action or a
                // Minimal API endpoint already gives when it binds that body, instead of the host's 500.
                case InvalidDataException malformedForm when MalformedForm.Is(malformedForm, httpContext.Request):
                    _LogBadHttpRequest(logger, malformedForm, StatusCodes.Status400BadRequest);
                    statusCode = StatusCodes.Status400BadRequest;
                    unreadableRequest = true;
                    problemDetails = problemDetailsCreator.BadRequest();
                    break;

                // The application's own exceptions, mapped through AddHeadlessProblemDetails(problems => ...). Every
                // framework-known case above runs first, and registering one of those types throws, so a mapping
                // never changes a framework status.
                case not null when problemMappings.Value.TryGetMapping(exception, out var mapping):
                    problemDetails = ErrorProblemDetails.Mapped(
                        problemDetailsCreator,
                        mapping.StatusCode,
                        mapping.Describe?.Invoke(exception)
                    );
                    statusCode = mapping.StatusCode;
                    break;

                // A deadlock or a serialization failure that did not arrive as a DbUpdateConcurrencyException: SQL
                // Server's, and any database's outside SaveChanges. The transaction was rolled back, so the same request
                // can be sent again. It follows the application's mappings because the exception thrown may be the
                // application's own, wrapping the driver's.
                case not null when _IsTransactionConflict(exception):
                    _LogDbConcurrencyException(logger, exception);
                    problemDetails = problemDetailsCreator.Conflict([GeneralErrors.ConcurrencyFailure()]);
                    statusCode = StatusCodes.Status409Conflict;
                    break;

                default:
                    return false;
            }
        }
        catch (OperationCanceledException)
        {
            // Cancellation has its own handling earlier in the switch — let it propagate.
            throw;
        }
        catch (Exception creatorError)
        {
            _LogCreatorFailed(logger, creatorError, exception.GetType().Name);
            return false;
        }

        // Accept-header gate (mirrors the deleted MvcApiExceptionFilter / MinimalApiExceptionFilter
        // gate): only emit a ProblemDetails JSON response when the client actually accepts JSON.
        // For non-JSON clients (e.g., a browser request that asks for HTML only), let the platform's
        // default page render. Empty/missing Accept counts as "accept everything".
        if (!_AcceptsJsonProblemDetails(httpContext.Request))
        {
            // The application's error page, if any, renders with the request's status instead of a 500.
            // UnreadableRequestDiagnostics keeps the middleware from logging it at Error.
            if (unreadableRequest && !httpContext.Response.HasStarted)
            {
                httpContext.Response.StatusCode = statusCode;
            }

            return false;
        }

        // Guard before mutating the response: setting StatusCode after the response has started
        // throws on Kestrel. Mirrors the OCE branch's HasStarted check for partial-write safety.
        if (httpContext.Response.HasStarted)
        {
            _LogResponseAlreadyStarted(logger, exception.GetType().Name);
            return false;
        }

        httpContext.Response.StatusCode = statusCode;
        ErrorProblemDetails.ApplyResponseHeaders(httpContext.Response, retryAfterSeconds, noStore);

        bool written;
        try
        {
            written = await problemDetailsService
                .TryWriteAsync(
                    new ProblemDetailsContext
                    {
                        HttpContext = httpContext,
                        Exception = exception,
                        ProblemDetails = problemDetails,
                    }
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancellation has its own handling earlier in the switch — let it propagate.
            throw;
        }
        catch (Exception primaryWriteError)
        {
            _LogPrimaryWriteFailed(logger, primaryWriteError, exception.GetType().Name);
            return false;
        }

        if (written)
        {
            return true;
        }

        if (httpContext.Response.HasStarted)
        {
            _LogResponseAlreadyStarted(logger, exception.GetType().Name);
            return false;
        }

        try
        {
            await httpContext
                .Response.WriteAsJsonAsync(
                    problemDetails,
                    jsonOptions.Value.SerializerOptions,
                    contentType: "application/problem+json",
                    cancellationToken: cancellationToken
                )
                .ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            // Client cancelled while we were writing the fallback body — nothing else we can do.
            return false;
        }
        catch (Exception fallbackError)
        {
            _LogFallbackWriteFailed(logger, fallbackError, fallbackError.GetType().Name);
            return false;
        }
    }

    private ProblemDetails _CreateNormalized(int statusCode)
    {
        var problemDetails = new ProblemDetails { Status = statusCode };
        problemDetailsCreator.Normalize(problemDetails);

        return problemDetails;
    }

    private static bool _IsLockAcquisitionTimeout(Exception ex)
    {
        return FrameworkMappedExceptions.IsLockAcquisitionTimeout(ex);
    }

    private static bool _IsDbUpdateConcurrencyException(Exception ex)
    {
        return FrameworkMappedExceptions.IsDbUpdateConcurrencyException(ex);
    }

    // The classifier also counts a unique violation, which sending the request again does not cure.
    private static bool _IsTransactionConflict(Exception ex)
    {
        return RelationalFaults.IsConcurrencyConflict(ex) && !RelationalFaults.IsUniqueViolation(ex);
    }

    // The If-Match check marks the request only after accepting the tag, and only on an endpoint that requires it. It
    // reads the request's features, not IIfMatchContext: a handler configured with CreateScopeForErrors runs in a fresh
    // service scope whose IIfMatchContext is empty.
    private static bool _SentIfMatchTag(HttpContext httpContext)
    {
        return httpContext.Features.Get<IfMatchTagAccepted>() is not null;
    }

    private string _LoggablePath(HttpContext httpContext)
    {
        return ILogPathRedactor.RedactAny(_pathRedactors, httpContext.Request.Path.Value ?? string.Empty);
    }

    private static bool _IsUniqueConstraintViolation(Exception ex, [NotNullWhen(true)] out DbException? dbException)
    {
        dbException = null;

        if (!FrameworkMappedExceptions.IsDbUpdateException(ex))
        {
            return false;
        }

        var inner = ex.InnerException;

        for (var depth = 0; inner is not null && depth < _MaxProviderExceptionDepth; depth++)
        {
            if (inner is DbException candidate && RelationalFaults.IsUniqueViolation(candidate))
            {
                dbException = candidate;

                return true;
            }

            inner = inner.InnerException;
        }

        return false;
    }

    private static bool _IsCancellationException(Exception? ex, int maxDepth = 20)
    {
        // Iterative walk capped at depth so a pathological/cyclic InnerException chain cannot blow
        // the stack. AggregateException's children are visited recursively with the remaining depth
        // budget so a pathological nested-AggregateException tree cannot exceed the same total cap.
        for (var depth = 0; ex is not null && depth < maxDepth; depth++)
        {
            if (ex is OperationCanceledException)
            {
                return true;
            }

            if (ex is AggregateException aggregate)
            {
                var remaining = maxDepth - depth - 1;

                if (remaining <= 0)
                {
                    return false;
                }

                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (_IsCancellationException(inner, remaining))
                    {
                        return true;
                    }
                }

                return false;
            }

            ex = ex.InnerException;
        }

        return false;
    }

    // Parsed once: the media types are compile-time constants, and each handled exception used to re-TryParse
    // all three strings and ParseList the Accept header twice through the two public helper calls.
    private static readonly MediaTypeHeaderValue _ProblemJsonMediaType = new(ContentTypes.Applications.ProblemJson);
    private static readonly MediaTypeHeaderValue _JsonMediaType = new(ContentTypes.Applications.Json);

    private static bool _AcceptsJsonProblemDetails(HttpRequest request)
    {
        return request.AcceptsAnyWithoutRejection(_ProblemJsonMediaType, _JsonMediaType, _ProblemJsonMediaType);
    }

    [LoggerMessage(
        EventId = 5002,
        EventName = "RequestCancelled",
        Level = LogLevel.Information,
        Message = "Client cancelled the request",
        SkipEnabledCheck = true
    )]
    private static partial void _LogRequestCanceled(ILogger logger);

    [LoggerMessage(
        EventId = 5003,
        EventName = "DbConcurrencyException",
        Level = LogLevel.Warning,
        Message = "Database concurrency exception occurred",
        SkipEnabledCheck = true
    )]
    private static partial void _LogDbConcurrencyException(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 5014,
        EventName = "LockAcquisitionTimeout",
        Level = LogLevel.Warning,
        Message = "A distributed lock was still held by another operation when the wait ran out",
        SkipEnabledCheck = true
    )]
    private static partial void _LogLockAcquisitionTimeout(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 5015,
        EventName = "BadHttpRequest",
        Level = LogLevel.Debug,
        Message = "The request could not be read and was answered with {StatusCode}",
        SkipEnabledCheck = true
    )]
    private static partial void _LogBadHttpRequest(ILogger logger, Exception exception, int statusCode);

    [LoggerMessage(
        EventId = 5013,
        EventName = "UniqueConstraintViolation",
        Level = LogLevel.Warning,
        Message = "Database unique constraint violation occurred ({ProviderException}, SQLSTATE {SqlState})",
        SkipEnabledCheck = true
    )]
    private static partial void _LogUniqueConstraintViolation(
        ILogger logger,
        string providerException,
        string? sqlState
    );

    [LoggerMessage(
        EventId = 5010,
        EventName = CrossTenantWriteException.FailureCategoryName,
        Level = LogLevel.Warning,
        Message = "Cross-tenant write exception occurred",
        SkipEnabledCheck = true
    )]
    private static partial void _LogCrossTenantWriteException(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 5011,
        EventName = "MissingTenantContext",
        Level = LogLevel.Warning,
        Message = "Missing tenant context for request: {ExceptionType} at {RequestPath}"
    )]
    private static partial void _LogMissingTenantContext(
        ILogger logger,
        Exception exception,
        string exceptionType,
        string requestPath
    );

    [LoggerMessage(
        EventId = 5012,
        EventName = "TenantResolutionMiddlewareMissing",
        Level = LogLevel.Warning,
        Message = "MissingTenantContextException was raised for {RequestPath} but TenantResolutionMiddleware "
            + "did not run for this request. Verify that UseHeadlessTenancy() is registered in the request "
            + "pipeline (after UseAuthentication() and before UseAuthorization())."
    )]
    private static partial void _LogTenantResolutionMiddlewareMissing(ILogger logger, string requestPath);

    [LoggerMessage(
        EventId = 5016,
        EventName = "ServiceUnavailableException",
        Level = LogLevel.Warning,
        Message = "A dependency the request needs is unavailable"
    )]
    private static partial void _LogServiceUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 5004,
        EventName = "RequestTimeoutException",
        Level = LogLevel.Warning,
        Message = "An operation timed out while serving the request"
    )]
    private static partial void _LogRequestTimeoutException(ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 5006,
        EventName = "ResponseAlreadyStarted",
        Level = LogLevel.Error,
        Message = "Cannot map {ExceptionType}: response has already started; client receives the partial response",
        SkipEnabledCheck = true
    )]
    private static partial void _LogResponseAlreadyStarted(ILogger logger, string exceptionType);

    [LoggerMessage(
        EventId = 5007,
        EventName = "FallbackWriteFailed",
        Level = LogLevel.Error,
        Message = "Failed to write fallback ProblemDetails response ({FallbackErrorType}); pipeline will produce the default response",
        SkipEnabledCheck = true
    )]
    private static partial void _LogFallbackWriteFailed(ILogger logger, Exception exception, string fallbackErrorType);

    [LoggerMessage(
        EventId = 5008,
        EventName = "PrimaryWriteFailed",
        Level = LogLevel.Warning,
        Message = "IProblemDetailsService.TryWriteAsync threw while writing ProblemDetails for {ExceptionType}; downstream handler or default response will run",
        SkipEnabledCheck = true
    )]
    private static partial void _LogPrimaryWriteFailed(ILogger logger, Exception exception, string exceptionType);

    [LoggerMessage(
        EventId = 5009,
        EventName = "ProblemDetailsCreatorFailed",
        Level = LogLevel.Warning,
        Message = "IProblemDetailsCreator factory threw while building ProblemDetails for {ExceptionType}; downstream handler or default response will run",
        SkipEnabledCheck = true
    )]
    private static partial void _LogCreatorFailed(ILogger logger, Exception exception, string exceptionType);
}
