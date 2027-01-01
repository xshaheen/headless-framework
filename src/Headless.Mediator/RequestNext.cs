// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Checks;
using Headless.Mediator.Internal;
using Headless.Primitives;

namespace Headless.Mediator;

/// <summary>The rest of the way from an <see cref="IRequestBehavior"/> to the handler: the behaviors after it, then the handler.</summary>
/// <remarks>It is a struct so that a behavior costs no allocation.</remarks>
/// <typeparam name="TRequest">The runtime type of the request.</typeparam>
/// <typeparam name="TResponse">The response type.</typeparam>
[StructLayout(LayoutKind.Auto)]
#pragma warning disable CA1815 // It is called and passed on, never compared, so equality would be public API with no use.
public readonly struct RequestNext<TRequest, TResponse>
    where TRequest : IBaseRequest
    where TResponse : IResultFactory<TResponse>
#pragma warning restore CA1815
{
    private readonly RequestRoute<TRequest, TResponse> _route;
    private readonly IRequestBehavior[] _behaviors;
    private readonly int _index;

    /// <summary>Creates one that calls <paramref name="handler"/>, to test a behavior on its own.</summary>
    /// <param name="handler">Takes the place of the handler.</param>
    /// <param name="services">What <see cref="Services"/> returns.</param>
    /// <exception cref="ArgumentNullException"><paramref name="handler"/> or <paramref name="services"/> is <see langword="null"/>.</exception>
    public RequestNext(Func<TRequest, CancellationToken, ValueTask<TResponse>> handler, IServiceProvider services)
        : this(new DelegateRoute<TRequest, TResponse>(Argument.IsNotNull(handler)), [], 0, Argument.IsNotNull(services))
    { }

    internal RequestNext(
        RequestRoute<TRequest, TResponse> route,
        IRequestBehavior[] behaviors,
        int index,
        IServiceProvider services
    )
    {
        _route = route;
        _behaviors = behaviors;
        _index = index;
        Services = services;
    }

    /// <summary>The services of the scope the request is sent in.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Runs the next behavior, or the handler after the last one.</summary>
    /// <param name="request">The request to pass on. The validators do not run again, so pass a changed one with care.</param>
    /// <param name="cancellationToken">The token to pass on.</param>
    /// <returns>The response.</returns>
    public ValueTask<TResponse> Invoke(TRequest request, CancellationToken cancellationToken)
    {
        return _index < _behaviors.Length
            ? _behaviors[_index]
                .InvokeAsync(
                    request,
                    new RequestNext<TRequest, TResponse>(_route, _behaviors, _index + 1, Services),
                    cancellationToken
                )
            : _route.HandleAsync(request, Services, cancellationToken);
    }
}
