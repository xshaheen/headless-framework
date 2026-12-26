// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Extensions to convert a <see cref="Result"/> or a <see cref="Result{T}"/> to a Minimal API <see cref="IResult"/> response. The endpoint picks the
/// success status: 200 or 204, 201, or 202. Errors are mapped to HTTP status codes as follows:
/// <list type="bullet">
///   <item><see cref="NotFoundError"/> → 404 Not Found</item>
///   <item><see cref="ValidationError"/> → 422 Unprocessable Entity</item>
///   <item><see cref="ForbiddenError"/> → 403 Forbidden, with the error's description as the <c>detail</c></item>
///   <item><see cref="UnauthorizedError"/> → 401 Unauthorized, with a carried error's description as the <c>detail</c></item>
///   <item><see cref="PreconditionFailedError"/> → 412 Precondition Failed</item>
///   <item><see cref="TooManyRequestsError"/> → 429 Too Many Requests, with a <c>Retry-After</c> header</item>
///   <item><see cref="ServiceUnavailableError"/> → 503 Service Unavailable, with <c>Cache-Control: no-store</c></item>
///   <item><see cref="ConflictError"/> → 409 Conflict</item>
///   <item>
///   <see cref="CustomError"/> → the status mapped through
///   <see cref="HeadlessProblemDetailsOptions.MapError{TError}"/>, or 409 Conflict
///   </item>
/// </list>
/// </summary>
/// <remarks>
/// The conversions build the problem body when the result executes, from the request's
/// <see cref="IProblemDetailsCreator"/>, so an endpoint returns them without injecting the creator.
/// </remarks>
[PublicAPI]
public static class ResultExtensions
{
    /// <summary>
    /// Converts a <see cref="Result"/> to an HTTP response: 204 No Content on success, or the appropriate
    /// problem-details response on failure.
    /// </summary>
    /// <param name="result">The result to convert.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiHttpResult ToHttpResult(this Result result)
    {
        return result.TryGetError(out var error) ? new ApiHttpResult(error) : ApiHttpResult.NoContent;
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an HTTP response: 200 OK with the value on success, or the
    /// appropriate problem-details response on failure.
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiHttpResult<T> ToHttpResult<T>(this Result<T> result)
        where T : notnull
    {
        return result.TryGetValue(out var value, out var error)
            ? new ApiHttpResult<T>(value)
            : new ApiHttpResult<T>(error);
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an HTTP response: 201 Created with the value and a <c>Location</c> field on
    /// success, or the appropriate problem-details response on failure.
    /// </summary>
    /// <typeparam name="T">The created resource type.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <param name="location">Builds the created resource's URI from the success value; called only on success.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiCreatedHttpResult<T> ToCreatedHttpResult<T>(this Result<T> result, Func<T, string> location)
        where T : notnull
    {
        Argument.IsNotNull(location);

        return result.TryGetValue(out var value, out var error)
            ? new ApiCreatedHttpResult<T>(value, location(value))
            : new ApiCreatedHttpResult<T>(error);
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an HTTP response: 202 Accepted with the value on success, or the
    /// appropriate problem-details response on failure. Use it when the work continues after the response.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiAcceptedHttpResult<T> ToAcceptedHttpResult<T>(this Result<T> result)
        where T : notnull
    {
        return result.TryGetValue(out var value, out var error)
            ? new ApiAcceptedHttpResult<T>(value, location: null)
            : new ApiAcceptedHttpResult<T>(error);
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an HTTP response: 202 Accepted with the value and a <c>Location</c> field
    /// on success, or the appropriate problem-details response on failure.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <param name="location">Builds the status monitor's URI from the success value; called only on success.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiAcceptedHttpResult<T> ToAcceptedHttpResult<T>(this Result<T> result, Func<T, string> location)
        where T : notnull
    {
        Argument.IsNotNull(location);

        return result.TryGetValue(out var value, out var error)
            ? new ApiAcceptedHttpResult<T>(value, location(value))
            : new ApiAcceptedHttpResult<T>(error);
    }

    /// <summary>
    /// Converts a <see cref="Result"/> to an HTTP response: 202 Accepted without a body on success, or the appropriate
    /// problem-details response on failure. Use it when the work continues after the response.
    /// </summary>
    /// <param name="result">The result to convert.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiAcceptedHttpResult ToAcceptedHttpResult(this Result result)
    {
        return result.TryGetError(out var error)
            ? new ApiAcceptedHttpResult(error)
            : new ApiAcceptedHttpResult(location: null);
    }

    /// <summary>
    /// Converts a <see cref="Result"/> to an HTTP response: 202 Accepted without a body and with a <c>Location</c> field
    /// on success, or the appropriate problem-details response on failure.
    /// </summary>
    /// <param name="result">The result to convert.</param>
    /// <param name="location">The status monitor's URI; written only on success.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="location"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static ApiAcceptedHttpResult ToAcceptedHttpResult(this Result result, string location)
    {
        Argument.IsNotNull(location);

        return result.TryGetError(out var error)
            ? new ApiAcceptedHttpResult(error)
            : new ApiAcceptedHttpResult(location);
    }

    /// <summary>
    /// Maps an <see cref="Error"/> to its problem-details HTTP response. Use it to compose a custom
    /// <c>Results&lt;...&gt;</c> union.
    /// </summary>
    /// <param name="error">The error to map.</param>
    /// <param name="httpContext">
    /// The current request; its services supply the <see cref="IProblemDetailsCreator"/> and the application's
    /// <see cref="HeadlessProblemDetailsOptions"/> mappings.
    /// </param>
    /// <returns>A problem HTTP result with the appropriate status code and body.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> or <paramref name="httpContext"/> is <see langword="null"/>.</exception>
    public static ProblemHttpResult ToHttpResult(this Error error, HttpContext httpContext)
    {
        Argument.IsNotNull(error);
        Argument.IsNotNull(httpContext);

        var services = httpContext.RequestServices;
        var problemDetails = ErrorProblemDetails.Create(
            error,
            services.GetRequiredService<IProblemDetailsCreator>(),
            ErrorProblemDetails.GetMappings(services),
            out var retryAfterSeconds,
            out var noStore
        );

        ErrorProblemDetails.ApplyResponseHeaders(httpContext.Response, retryAfterSeconds, noStore);

        return TypedResults.Problem(problemDetails);
    }
}
