// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Headless.Api;

/// <summary>
/// Extensions to convert a <see cref="Result"/> or a <see cref="Result{T}"/> to a Minimal API <see cref="IResult"/> response. The endpoint picks the
/// success status: 200 or 204, 201, or 202. Errors are mapped to HTTP status codes as follows:
/// <list type="bullet">
///   <item><see cref="InvalidRequestError"/> → 400 Bad Request</item>
///   <item><see cref="NotFoundError"/> → 404 Not Found</item>
///   <item><see cref="ValidationError"/> → 422 Unprocessable Entity</item>
///   <item><see cref="ForbiddenError"/> → 403 Forbidden, with the error's description as the <c>detail</c></item>
///   <item><see cref="UnauthenticatedError"/> → 401 Unauthorized, with a carried error's description as the <c>detail</c></item>
///   <item><see cref="PreconditionFailedError"/> → 412 Precondition Failed</item>
///   <item><see cref="RateLimitedError"/> → 429 Too Many Requests, with a <c>Retry-After</c> header</item>
///   <item><see cref="UnavailableError"/> → 503 Service Unavailable, with <c>Cache-Control: no-store</c></item>
///   <item><see cref="ConflictError"/> → 409 Conflict</item>
///   <item>
///   An application's own error type → the status mapped through
///   <see cref="HeadlessProblemDetailsOptions.MapError{TError}"/>, or the status of the kind it derives from
///   </item>
/// </list>
/// </summary>
/// <remarks>
/// The conversions build the problem body when the result executes, from the request's
/// <see cref="IProblemDetailsCreator"/>, so an endpoint returns them without injecting the creator.
/// A <c>Results&lt;...&gt;</c> union does not show its error to a unit of work: return the <see cref="Result"/> from the
/// block, and convert it after the unit ends.
/// </remarks>
public static class ResultExtensions
{
    /// <summary>
    /// Converts a <see cref="Result"/> to an HTTP response: 204 No Content on success, or the appropriate
    /// problem-details response on failure.
    /// </summary>
    /// <param name="result">The result to convert.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static Results<NoContent, ApiErrorHttpResult> ToHttpResult(this Result result)
    {
        return result.TryGetError(out var error) ? error.ToHttpResult() : TypedResults.NoContent();
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an HTTP response: 200 OK with the value on success, or the
    /// appropriate problem-details response on failure.
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static Results<Ok<T>, ApiErrorHttpResult> ToHttpResult<T>(this Result<T> result)
        where T : notnull
    {
        return result.TryGetValue(out var value, out var error) ? TypedResults.Ok(value) : error.ToHttpResult();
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
    public static Results<Created<T>, ApiErrorHttpResult> ToCreatedHttpResult<T>(
        this Result<T> result,
        Func<T, string> location
    )
        where T : notnull
    {
        Argument.IsNotNull(location);

        return result.TryGetValue(out var value, out var error)
            ? TypedResults.Created(location(value), value)
            : error.ToHttpResult();
    }

    /// <summary>
    /// Converts a <see cref="Result{T}"/> to an HTTP response: 202 Accepted with the value on success, or the
    /// appropriate problem-details response on failure. Use it when the work continues after the response.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="result">The result to convert.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static Results<Accepted<T>, ApiErrorHttpResult> ToAcceptedHttpResult<T>(this Result<T> result)
        where T : notnull
    {
        return result.TryGetValue(out var value, out var error)
            ? TypedResults.Accepted((string?)null, value)
            : error.ToHttpResult();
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
    public static Results<Accepted<T>, ApiErrorHttpResult> ToAcceptedHttpResult<T>(
        this Result<T> result,
        Func<T, string> location
    )
        where T : notnull
    {
        Argument.IsNotNull(location);

        return result.TryGetValue(out var value, out var error)
            ? TypedResults.Accepted(location(value), value)
            : error.ToHttpResult();
    }

    /// <summary>
    /// Converts a <see cref="Result"/> to an HTTP response: 202 Accepted without a body on success, or the appropriate
    /// problem-details response on failure. Use it when the work continues after the response.
    /// </summary>
    /// <param name="result">The result to convert.</param>
    /// <returns>An OpenAPI-aware HTTP result representing the response.</returns>
    /// <exception cref="InvalidOperationException"><paramref name="result"/> was never assigned.</exception>
    public static Results<Accepted, ApiErrorHttpResult> ToAcceptedHttpResult(this Result result)
    {
        return result.TryGetError(out var error) ? error.ToHttpResult() : TypedResults.Accepted((string?)null);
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
    public static Results<Accepted, ApiErrorHttpResult> ToAcceptedHttpResult(this Result result, string location)
    {
        Argument.IsNotNull(location);

        return result.TryGetError(out var error) ? error.ToHttpResult() : TypedResults.Accepted(location);
    }

    /// <summary>
    /// Converts an <see cref="Error"/> to its problem-details response. Use it to answer an error you hold, alone or as
    /// a case of your own <c>Results&lt;...&gt;</c> union.
    /// </summary>
    /// <param name="error">The error to convert.</param>
    /// <returns>A result that builds the problem from the request's services when it executes.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="error"/> is <see langword="null"/>.</exception>
    public static ApiErrorHttpResult ToHttpResult(this Error error)
    {
        Argument.IsNotNull(error);

        return new ApiErrorHttpResult(error);
    }
}
