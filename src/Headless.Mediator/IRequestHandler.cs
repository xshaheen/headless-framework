// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Mediator;

/// <summary>Handles a request that returns no value.</summary>
/// <typeparam name="TRequest">The request it handles.</typeparam>
public interface IRequestHandler<in TRequest> : IRequestHandler<TRequest, Result>
    where TRequest : IRequest;

/// <summary>Handles a request that returns a <typeparamref name="TResponse"/>.</summary>
/// <remarks>
/// The module generated for the project registers every handler of the project as a scoped service, so a new handler
/// needs no registration. A handler serves the exact type <typeparamref name="TRequest"/>, not the types derived from it.
/// </remarks>
/// <typeparam name="TRequest">The request it handles.</typeparam>
/// <typeparam name="TResponse">What it returns.</typeparam>
public interface IRequestHandler<in TRequest, TResponse>
    where TRequest : IRequest<TResponse>
    where TResponse : IResultFactory<TResponse>
{
    /// <summary>Handles <paramref name="request"/>.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">The token the sender passed.</param>
    /// <returns>The value, or the reason the request failed.</returns>
    ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken cancellationToken);
}
