// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Mediator;

/// <summary>
/// Sends a request to its one handler. It is a scoped service: the handler, the behaviors, and the validators come from
/// the scope it was resolved from.
/// </summary>
/// <remarks>
/// Every registered <c>IValidator&lt;TRequest&gt;</c> runs once before the first <see cref="IRequestBehavior"/>, then the
/// behaviors run in the order of their registration, then the handler.
/// </remarks>
[PublicAPI]
public interface ISender
{
    /// <summary>Sends a request that returns nothing.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">A token the validators, the behaviors, and the handler receive.</param>
    /// <returns>A task that completes when the request is handled.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The type of <paramref name="request"/> has no handler.</exception>
    /// <exception cref="ValidationFailedException">A validator refused <paramref name="request"/>.</exception>
    ValueTask Send(IRequest request, CancellationToken cancellationToken = default);

    /// <summary>Sends a request and returns its response.</summary>
    /// <typeparam name="TResponse">The response type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">A token the validators, the behaviors, and the handler receive.</param>
    /// <returns>What the handler returned, or what a behavior returned in its place.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="request"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The type of <paramref name="request"/> has no handler.</exception>
    /// <exception cref="ValidationFailedException">A validator refused <paramref name="request"/>.</exception>
    ValueTask<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default);
}
