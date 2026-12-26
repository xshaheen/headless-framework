// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Mediator;

/// <summary>
/// Runs around the handler of every request. Register one with
/// <c>services.AddSingleton&lt;IRequestBehavior, MyBehavior&gt;()</c>, or with a shorter lifetime when it holds state of
/// one scope. The first one registered is the outermost.
/// </summary>
/// <remarks>
/// <para>
/// One class serves all requests. A behavior that is for some of them tests the request, such as
/// <c>if (request is not IAudited)</c>, and calls <c>next</c> for the others. A constraint on the method cannot narrow
/// it: the compiler refuses one that the interface does not have.
/// </para>
/// <para>
/// A singleton behavior gets the services of the current scope from
/// <see cref="RequestNext{TRequest, TResponse}.Services"/>. Registering an instance instead of a type, or a transient,
/// costs an allocation for each send.
/// </para>
/// </remarks>
[PublicAPI]
public interface IRequestBehavior
{
    /// <summary>
    /// Handles <paramref name="request"/> by calling <paramref name="next"/>, or answers it without the handler by not
    /// calling it.
    /// </summary>
    /// <typeparam name="TRequest">The runtime type of the request.</typeparam>
    /// <typeparam name="TResponse">
    /// The response type. For an <see cref="IRequest"/> it is a type of the framework that holds nothing, whose
    /// <see langword="default"/> is the answer to return without calling <paramref name="next"/>.
    /// </typeparam>
    /// <param name="request">The request, which its validators accepted.</param>
    /// <param name="next">The rest of the way to the handler. Each call runs it again, which is how a behavior retries.</param>
    /// <param name="cancellationToken">The token the sender passed.</param>
    /// <returns>The response.</returns>
    ValueTask<TResponse> Handle<TRequest, TResponse>(
        TRequest request,
        RequestNext<TRequest, TResponse> next,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest;
}
