// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Headless.Api;

/// <summary>
/// Dispatches a mediator request and converts its <see cref="Result"/> or <see cref="Result{T}"/> to an OpenAPI-aware Minimal API result in
/// one call, so a route handler stays a one-liner with no mapping logic at the edge.
/// </summary>
/// <remarks>
/// A <see langword="null"/> request, which is what a nullable body parameter binds from an empty body, answers
/// 400 Bad Request without reaching the mediator. The problem body is built when
/// the result executes, from the request's <see cref="IProblemDetailsCreator"/>.
/// </remarks>
public static class HeadlessSenderExtensions
{
    /// <summary>
    /// Sends <paramref name="request"/> and returns 204 No Content on success, or the error's problem-details response.
    /// </summary>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="request">The request to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static async Task<Results<NoContent, ApiErrorHttpResult>> DispatchAsync(
        this ISender sender,
        IRequest<Result>? request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        if (request is null)
        {
            return Error.InvalidRequest().ToHttpResult();
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return result.ToHttpResult();
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns 200 OK with the handler's value on success, or the error's
    /// problem-details response.
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="request">The request to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static async Task<Results<Ok<T>, ApiErrorHttpResult>> DispatchAsync<T>(
        this ISender sender,
        IRequest<Result<T>>? request,
        CancellationToken cancellationToken = default
    )
        where T : notnull
    {
        Argument.IsNotNull(sender);

        if (request is null)
        {
            return Error.InvalidRequest().ToHttpResult();
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return result.ToHttpResult();
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns 201 Created with the handler's value and a <c>Location</c> field
    /// on success, or the error's problem-details response.
    /// </summary>
    /// <typeparam name="T">The created resource type.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="request">The request to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="location">Builds the created resource's URI from the success value; called only on success.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> or <paramref name="location"/> is <see langword="null"/>.</exception>
    public static async Task<Results<Created<T>, ApiErrorHttpResult>> DispatchCreatedAsync<T>(
        this ISender sender,
        IRequest<Result<T>>? request,
        Func<T, string> location,
        CancellationToken cancellationToken = default
    )
        where T : notnull
    {
        Argument.IsNotNull(sender);
        Argument.IsNotNull(location);

        if (request is null)
        {
            return Error.InvalidRequest().ToHttpResult();
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return result.ToCreatedHttpResult(location);
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns 202 Accepted with the handler's value on success, or the error's
    /// problem-details response. Use it when the handler only starts the work, such as enqueuing a job.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="request">The request to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static Task<Results<Accepted<T>, ApiErrorHttpResult>> DispatchAcceptedAsync<T>(
        this ISender sender,
        IRequest<Result<T>>? request,
        CancellationToken cancellationToken = default
    )
        where T : notnull
    {
        Argument.IsNotNull(sender);

        return _DispatchAcceptedAsync(sender, request, location: null, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns 202 Accepted with the handler's value and a <c>Location</c> field
    /// on success, or the error's problem-details response.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="request">The request to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="location">Builds the status monitor's URI from the success value; called only on success.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> or <paramref name="location"/> is <see langword="null"/>.</exception>
    public static Task<Results<Accepted<T>, ApiErrorHttpResult>> DispatchAcceptedAsync<T>(
        this ISender sender,
        IRequest<Result<T>>? request,
        Func<T, string> location,
        CancellationToken cancellationToken = default
    )
        where T : notnull
    {
        Argument.IsNotNull(sender);
        Argument.IsNotNull(location);

        return _DispatchAcceptedAsync(sender, request, location, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns 202 Accepted without a body on success, or the error's
    /// problem-details response. Use it when the handler only starts the work, such as enqueuing a job.
    /// </summary>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="request">The request to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static Task<Results<Accepted, ApiErrorHttpResult>> DispatchAcceptedAsync(
        this ISender sender,
        IRequest<Result>? request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        return _DispatchAcceptedAsync(sender, request, location: null, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="request"/> and returns 202 Accepted without a body and with a <c>Location</c> field on
    /// success, or the error's problem-details response.
    /// </summary>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="request">The request to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="location">The status monitor's URI; written only on success.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> or <paramref name="location"/> is <see langword="null"/>.</exception>
    public static Task<Results<Accepted, ApiErrorHttpResult>> DispatchAcceptedAsync(
        this ISender sender,
        IRequest<Result>? request,
        string location,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);
        Argument.IsNotNull(location);

        return _DispatchAcceptedAsync(sender, request, location, cancellationToken);
    }

    private static async Task<Results<Accepted<T>, ApiErrorHttpResult>> _DispatchAcceptedAsync<T>(
        ISender sender,
        IRequest<Result<T>>? request,
        Func<T, string>? location,
        CancellationToken cancellationToken
    )
        where T : notnull
    {
        if (request is null)
        {
            return Error.InvalidRequest().ToHttpResult();
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return location is null ? result.ToAcceptedHttpResult() : result.ToAcceptedHttpResult(location);
    }

    private static async Task<Results<Accepted, ApiErrorHttpResult>> _DispatchAcceptedAsync(
        ISender sender,
        IRequest<Result>? request,
        string? location,
        CancellationToken cancellationToken
    )
    {
        if (request is null)
        {
            return Error.InvalidRequest().ToHttpResult();
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return location is null ? result.ToAcceptedHttpResult() : result.ToAcceptedHttpResult(location);
    }
}
