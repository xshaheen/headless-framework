// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Mediator;

namespace Headless.Api;

/// <summary>
/// Dispatches a mediator request and converts its <see cref="ApiResult"/> to an OpenAPI-aware Minimal API result in
/// one call, so a route handler stays a one-liner with no mapping logic at the edge.
/// </summary>
/// <remarks>
/// A <see langword="null"/> request, which is what a nullable body parameter binds from an empty body, answers
/// 400 Bad Request without reaching the mediator, as the MVC controller helpers do. The problem body is built when
/// the result executes, from the request's <see cref="IProblemDetailsCreator"/>.
/// </remarks>
[PublicAPI]
public static class HeadlessSenderExtensions
{
    /// <summary>
    /// Sends <paramref name="request"/> and returns 204 No Content on success, or the error's problem-details
    /// response.
    /// </summary>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="request">The request to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static async ValueTask<ApiResultHttpResult> DispatchAsync(
        this ISender sender,
        IRequest<ApiResult>? request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        if (request is null)
        {
            return new ApiResultHttpResult(MalformedRequestError.Instance);
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult(result);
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
    public static async ValueTask<ApiResultHttpResult<T>> DispatchAsync<T>(
        this ISender sender,
        IRequest<ApiResult<T>>? request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        if (request is null)
        {
            return new ApiResultHttpResult<T>(MalformedRequestError.Instance);
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<T>(result);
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
    public static async ValueTask<ApiResultCreatedHttpResult<T>> DispatchCreatedAsync<T>(
        this ISender sender,
        IRequest<ApiResult<T>>? request,
        Func<T, string> location,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);
        Argument.IsNotNull(location);

        if (request is null)
        {
            return new ApiResultCreatedHttpResult<T>(MalformedRequestError.Instance);
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultCreatedHttpResult<T>(result, location);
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
    public static ValueTask<ApiResultAcceptedHttpResult<T>> DispatchAcceptedAsync<T>(
        this ISender sender,
        IRequest<ApiResult<T>>? request,
        CancellationToken cancellationToken = default
    )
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
    public static ValueTask<ApiResultAcceptedHttpResult<T>> DispatchAcceptedAsync<T>(
        this ISender sender,
        IRequest<ApiResult<T>>? request,
        Func<T, string> location,
        CancellationToken cancellationToken = default
    )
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
    public static ValueTask<ApiResultAcceptedHttpResult> DispatchAcceptedAsync(
        this ISender sender,
        IRequest<ApiResult>? request,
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
    public static ValueTask<ApiResultAcceptedHttpResult> DispatchAcceptedAsync(
        this ISender sender,
        IRequest<ApiResult>? request,
        string location,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);
        Argument.IsNotNull(location);

        return _DispatchAcceptedAsync(sender, request, location, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="command"/> and returns 204 No Content on success, or the error's problem-details
    /// response.
    /// </summary>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="command">The command to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static async ValueTask<ApiResultHttpResult> DispatchAsync(
        this ISender sender,
        ICommand<ApiResult>? command,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        if (command is null)
        {
            return new ApiResultHttpResult(MalformedRequestError.Instance);
        }

        var result = await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult(result);
    }

    /// <summary>
    /// Sends <paramref name="command"/> and returns 200 OK with the handler's value on success, or the error's
    /// problem-details response.
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="command">The command to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static async ValueTask<ApiResultHttpResult<T>> DispatchAsync<T>(
        this ISender sender,
        ICommand<ApiResult<T>>? command,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        if (command is null)
        {
            return new ApiResultHttpResult<T>(MalformedRequestError.Instance);
        }

        var result = await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<T>(result);
    }

    /// <summary>
    /// Sends <paramref name="command"/> and returns 201 Created with the handler's value and a <c>Location</c> field
    /// on success, or the error's problem-details response.
    /// </summary>
    /// <typeparam name="T">The created resource type.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="command">The command to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="location">Builds the created resource's URI from the success value; called only on success.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> or <paramref name="location"/> is <see langword="null"/>.</exception>
    public static async ValueTask<ApiResultCreatedHttpResult<T>> DispatchCreatedAsync<T>(
        this ISender sender,
        ICommand<ApiResult<T>>? command,
        Func<T, string> location,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);
        Argument.IsNotNull(location);

        if (command is null)
        {
            return new ApiResultCreatedHttpResult<T>(MalformedRequestError.Instance);
        }

        var result = await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultCreatedHttpResult<T>(result, location);
    }

    /// <summary>
    /// Sends <paramref name="command"/> and returns 202 Accepted with the handler's value on success, or the error's
    /// problem-details response. Use it when the handler only starts the work, such as enqueuing a job.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="command">The command to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static ValueTask<ApiResultAcceptedHttpResult<T>> DispatchAcceptedAsync<T>(
        this ISender sender,
        ICommand<ApiResult<T>>? command,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        return _DispatchAcceptedAsync(sender, command, location: null, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="command"/> and returns 202 Accepted with the handler's value and a <c>Location</c> field
    /// on success, or the error's problem-details response.
    /// </summary>
    /// <typeparam name="T">The accepted value type, typically a status or tracking resource.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="command">The command to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="location">Builds the status monitor's URI from the success value; called only on success.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> or <paramref name="location"/> is <see langword="null"/>.</exception>
    public static ValueTask<ApiResultAcceptedHttpResult<T>> DispatchAcceptedAsync<T>(
        this ISender sender,
        ICommand<ApiResult<T>>? command,
        Func<T, string> location,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);
        Argument.IsNotNull(location);

        return _DispatchAcceptedAsync(sender, command, location, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="command"/> and returns 202 Accepted without a body on success, or the error's
    /// problem-details response. Use it when the handler only starts the work, such as enqueuing a job.
    /// </summary>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="command">The command to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static ValueTask<ApiResultAcceptedHttpResult> DispatchAcceptedAsync(
        this ISender sender,
        ICommand<ApiResult>? command,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        return _DispatchAcceptedAsync(sender, command, location: null, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="command"/> and returns 202 Accepted without a body and with a <c>Location</c> field on
    /// success, or the error's problem-details response.
    /// </summary>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="command">The command to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="location">The status monitor's URI; written only on success.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> or <paramref name="location"/> is <see langword="null"/>.</exception>
    public static ValueTask<ApiResultAcceptedHttpResult> DispatchAcceptedAsync(
        this ISender sender,
        ICommand<ApiResult>? command,
        string location,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);
        Argument.IsNotNull(location);

        return _DispatchAcceptedAsync(sender, command, location, cancellationToken);
    }

    /// <summary>
    /// Sends <paramref name="query"/> and returns 204 No Content on success, or the error's problem-details response.
    /// </summary>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="query">The query to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static async ValueTask<ApiResultHttpResult> DispatchAsync(
        this ISender sender,
        IQuery<ApiResult>? query,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        if (query is null)
        {
            return new ApiResultHttpResult(MalformedRequestError.Instance);
        }

        var result = await sender.Send(query, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult(result);
    }

    /// <summary>
    /// Sends <paramref name="query"/> and returns 200 OK with the handler's value on success, or the error's
    /// problem-details response.
    /// </summary>
    /// <typeparam name="T">The success value type.</typeparam>
    /// <param name="sender">The mediator sender.</param>
    /// <param name="query">The query to send, or <see langword="null"/> when binding produced none.</param>
    /// <param name="cancellationToken">The request-aborted token.</param>
    /// <returns>The HTTP result for the handler's outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="sender"/> is <see langword="null"/>.</exception>
    public static async ValueTask<ApiResultHttpResult<T>> DispatchAsync<T>(
        this ISender sender,
        IQuery<ApiResult<T>>? query,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(sender);

        if (query is null)
        {
            return new ApiResultHttpResult<T>(MalformedRequestError.Instance);
        }

        var result = await sender.Send(query, cancellationToken).ConfigureAwait(false);

        return new ApiResultHttpResult<T>(result);
    }

    private static async ValueTask<ApiResultAcceptedHttpResult<T>> _DispatchAcceptedAsync<T>(
        ISender sender,
        ICommand<ApiResult<T>>? command,
        Func<T, string>? location,
        CancellationToken cancellationToken
    )
    {
        if (command is null)
        {
            return new ApiResultAcceptedHttpResult<T>(MalformedRequestError.Instance);
        }

        var result = await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultAcceptedHttpResult<T>(result, location);
    }

    private static async ValueTask<ApiResultAcceptedHttpResult> _DispatchAcceptedAsync(
        ISender sender,
        ICommand<ApiResult>? command,
        string? location,
        CancellationToken cancellationToken
    )
    {
        if (command is null)
        {
            return new ApiResultAcceptedHttpResult(MalformedRequestError.Instance);
        }

        var result = await sender.Send(command, cancellationToken).ConfigureAwait(false);

        return new ApiResultAcceptedHttpResult(result, location);
    }

    private static async ValueTask<ApiResultAcceptedHttpResult<T>> _DispatchAcceptedAsync<T>(
        ISender sender,
        IRequest<ApiResult<T>>? request,
        Func<T, string>? location,
        CancellationToken cancellationToken
    )
    {
        if (request is null)
        {
            return new ApiResultAcceptedHttpResult<T>(MalformedRequestError.Instance);
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultAcceptedHttpResult<T>(result, location);
    }

    private static async ValueTask<ApiResultAcceptedHttpResult> _DispatchAcceptedAsync(
        ISender sender,
        IRequest<ApiResult>? request,
        string? location,
        CancellationToken cancellationToken
    )
    {
        if (request is null)
        {
            return new ApiResultAcceptedHttpResult(MalformedRequestError.Instance);
        }

        var result = await sender.Send(request, cancellationToken).ConfigureAwait(false);

        return new ApiResultAcceptedHttpResult(result, location);
    }
}
