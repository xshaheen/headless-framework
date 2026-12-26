// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Mediator;

/// <summary>Handles a request that returns nothing.</summary>
/// <remarks>
/// The module generated for the project registers every handler of the project as a scoped service, so a new handler
/// needs no registration. A handler serves the exact type <typeparamref name="TRequest"/>, not the types derived from it.
/// </remarks>
/// <typeparam name="TRequest">The request it handles.</typeparam>
[PublicAPI]
public interface IRequestHandler<in TRequest>
    where TRequest : IRequest
{
    /// <summary>Handles <paramref name="request"/>.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The token the sender passed.</param>
    /// <returns>A task that completes when the request is handled.</returns>
    ValueTask Handle(TRequest request, CancellationToken cancellationToken);
}

/// <summary>Handles a request that returns a <typeparamref name="TResponse"/>.</summary>
/// <remarks>
/// The module generated for the project registers every handler of the project as a scoped service, so a new handler
/// needs no registration. A handler serves the exact type <typeparamref name="TRequest"/>, not the types derived from it.
/// </remarks>
/// <typeparam name="TRequest">The request it handles.</typeparam>
/// <typeparam name="TResponse">What it returns.</typeparam>
[PublicAPI]
public interface IRequestHandler<in TRequest, TResponse>
    where TRequest : IRequest<TResponse>
{
    /// <summary>Handles <paramref name="request"/>.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The token the sender passed.</param>
    /// <returns>The response.</returns>
    ValueTask<TResponse> Handle(TRequest request, CancellationToken cancellationToken);
}
