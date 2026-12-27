// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Headless.Api;

/// <summary>
/// Extensions to convert a <see cref="Result"/> or a <see cref="Result{T}"/> to an MVC <see cref="ActionResult"/> response. The action picks the
/// success status: 200 or 204, 201, or 202. Errors are mapped to HTTP status codes as follows:
/// <list type="bullet">
///   <item><see cref="InvalidRequestError"/> → 400 Bad Request</item>
///   <item><see cref="NotFoundError"/> → 404 Not Found</item>
///   <item><see cref="ValidationError"/> → 422 Unprocessable Entity</item>
///   <item><see cref="ForbiddenError"/> → 403 Forbidden</item>
///   <item><see cref="UnauthenticatedError"/> → 401 Unauthorized</item>
///   <item><see cref="PreconditionFailedError"/> → 412 Precondition Failed</item>
///   <item><see cref="RateLimitedError"/> → 429 Too Many Requests, with a <c>Retry-After</c> header</item>
///   <item><see cref="UnavailableError"/> → 503 Service Unavailable, with <c>Cache-Control: no-store</c></item>
///   <item><see cref="ConflictError"/> → 409 Conflict</item>
///   <item>
///   <see cref="CustomError"/> → the status mapped through
///   <see cref="HeadlessProblemDetailsOptions.MapError{TError}"/>, or 409 Conflict
///   </item>
/// </list>
/// </summary>
[PublicAPI]
public static class ResultMvcExtensions
{
    /// <summary>
    /// Converts a <see cref="Result"/> to an MVC action result: 204 No Content on success, or the appropriate
    /// problem-details response on failure.
    /// </summary>
    /// <param name="result">The result to convert.</param>
    /// <param name="controller">The controller instance used to create action results.</param>
    /// <param name="creator">The problem-details creator used to build error responses.</param>
    /// <returns>An OpenAPI-aware action result representing the HTTP response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiActionResult ToActionResult(
        this Result result,
        ControllerBase controller,
        IProblemDetailsCreator creator
    )
    {
        return new ApiActionResult(
            result.TryGetError(out var error) ? error.ToActionResult(controller, creator) : controller.NoContent()
        );
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an MVC action result: 200 OK with the value on success, or the appropriate problem-details response on failure.
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <param name="controller">The controller instance used to create action results.</param>
    /// <param name="creator">The problem-details creator used to build error responses.</param>
    /// <returns>An OpenAPI-aware action result representing the HTTP response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiActionResult<T> ToActionResult<T>(
        this Result<T> result,
        ControllerBase controller,
        IProblemDetailsCreator creator
    )
        where T : notnull
    {
        // Branch instead of Match: both lambdas would capture `controller`/`creator` and allocate on every response.
        if (!result.TryGetValue(out var value, out var error))
        {
            return new ApiActionResult<T>(error.ToActionResult(controller, creator));
        }

        return new ApiActionResult<T>(controller.Ok(value));
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an MVC action result: 201 Created with the value and a <c>Location</c> field
    /// on success, or the appropriate problem-details response on failure.
    /// </summary>
    /// <typeparam name="T">The created resource type.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <param name="controller">The controller instance used to create action results.</param>
    /// <param name="creator">The problem-details creator used to build error responses.</param>
    /// <param name="location">Builds the created resource's URI from the success value; called only on success.</param>
    /// <returns>An OpenAPI-aware action result representing the HTTP response.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiCreatedActionResult<T> ToCreatedActionResult<T>(
        this Result<T> result,
        ControllerBase controller,
        IProblemDetailsCreator creator,
        Func<T, string> location
    )
        where T : notnull
    {
        Argument.IsNotNull(location);

        return new ApiCreatedActionResult<T>(
            result.TryGetValue(out var value, out var error)
                ? controller.Created(location(value), value)
                : error.ToActionResult(controller, creator)
        );
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an MVC action result: 202 Accepted with the value on success, or the appropriate problem-details response on failure. Use it when the work continues after
    /// the response.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <param name="controller">The controller instance used to create action results.</param>
    /// <param name="creator">The problem-details creator used to build error responses.</param>
    /// <returns>An OpenAPI-aware action result representing the HTTP response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiAcceptedActionResult<T> ToAcceptedActionResult<T>(
        this Result<T> result,
        ControllerBase controller,
        IProblemDetailsCreator creator
    )
        where T : notnull
    {
        return new ApiAcceptedActionResult<T>(
            result.TryGetValue(out var value, out var error)
                // Pass the URI explicitly: Accepted(value) binds to Accepted(string uri) when T is string.
                ? controller.Accepted(uri: (string?)null, value)
                : error.ToActionResult(controller, creator)
        );
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an MVC action result: 202 Accepted with the value and a <c>Location</c> field
    /// on success, or the appropriate problem-details response on failure.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <param name="controller">The controller instance used to create action results.</param>
    /// <param name="creator">The problem-details creator used to build error responses.</param>
    /// <param name="location">Builds the status monitor's URI from the success value; called only on success.</param>
    /// <returns>An OpenAPI-aware action result representing the HTTP response.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiAcceptedActionResult<T> ToAcceptedActionResult<T>(
        this Result<T> result,
        ControllerBase controller,
        IProblemDetailsCreator creator,
        Func<T, string> location
    )
        where T : notnull
    {
        Argument.IsNotNull(location);

        return new ApiAcceptedActionResult<T>(
            result.TryGetValue(out var value, out var error)
                ? controller.Accepted(location(value), value)
                : error.ToActionResult(controller, creator)
        );
    }

    /// <summary>
    /// Converts a <see cref="Result"/> to an MVC action result: 202 Accepted without a body on success, or the
    /// appropriate problem-details response on failure. Use it when the work continues after the response.
    /// </summary>
    /// <param name="result">The result to convert.</param>
    /// <param name="controller">The controller instance used to create action results.</param>
    /// <param name="creator">The problem-details creator used to build error responses.</param>
    /// <returns>An OpenAPI-aware action result representing the HTTP response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiAcceptedActionResult ToAcceptedActionResult(
        this Result result,
        ControllerBase controller,
        IProblemDetailsCreator creator
    )
    {
        return new ApiAcceptedActionResult(
            result.TryGetError(out var error) ? error.ToActionResult(controller, creator) : controller.Accepted()
        );
    }

    /// <summary>
    /// Converts a <see cref="Result"/> to an MVC action result: 202 Accepted without a body and with a <c>Location</c>
    /// field on success, or the appropriate problem-details response on failure.
    /// </summary>
    /// <param name="result">The result to convert.</param>
    /// <param name="controller">The controller instance used to create action results.</param>
    /// <param name="creator">The problem-details creator used to build error responses.</param>
    /// <param name="location">The status monitor's URI; written only on success.</param>
    /// <returns>An OpenAPI-aware action result representing the HTTP response.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiAcceptedActionResult ToAcceptedActionResult(
        this Result result,
        ControllerBase controller,
        IProblemDetailsCreator creator,
        string location
    )
    {
        Argument.IsNotNull(location);

        return new ApiAcceptedActionResult(
            result.TryGetError(out var error)
                ? error.ToActionResult(controller, creator)
                : controller.Accepted(uri: location)
        );
    }

    /// <summary>
    /// Maps an <see cref="Error"/> to its problem-details MVC action result.
    /// </summary>
    /// <param name="error">The error to map.</param>
    /// <param name="controller">The controller instance used to create action results.</param>
    /// <param name="creator">The problem-details creator used to build the response body.</param>
    /// <returns>An <see cref="ActionResult"/> with the appropriate HTTP status code and problem-details body.</returns>
    public static ActionResult ToActionResult(
        this Error error,
        ControllerBase controller,
        IProblemDetailsCreator creator
    )
    {
        var problemDetails = ErrorProblemDetails.Create(
            error,
            creator,
            ErrorProblemDetails.GetMappings(controller.HttpContext?.RequestServices),
            out var retryAfterSeconds,
            out var noStore
        );

        ErrorProblemDetails.ApplyResponseHeaders(controller.HttpContext?.Response, retryAfterSeconds, noStore);

        // The controller helpers keep the typed results (ConflictObjectResult, ...) callers and filters may match on.
        return problemDetails.Status switch
        {
            StatusCodes.Status400BadRequest => controller.BadRequest(problemDetails),
            StatusCodes.Status404NotFound => controller.NotFound(problemDetails),
            StatusCodes.Status422UnprocessableEntity => controller.UnprocessableEntity(problemDetails),
            StatusCodes.Status401Unauthorized => controller.Unauthorized(problemDetails),
            StatusCodes.Status409Conflict => controller.Conflict(problemDetails),
            _ => new ObjectResult(problemDetails) { StatusCode = problemDetails.Status },
        };
    }
}
