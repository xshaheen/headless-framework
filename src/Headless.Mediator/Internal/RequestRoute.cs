// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Mediator.Internal;

/// <summary>
/// The way from one request type to its handler. Each is closed over its types where the handler is registered, so a send
/// needs no reflection.
/// </summary>
/// <param name="key">What the route serves.</param>
/// <param name="handlerType">The class that was registered for it, for messages only.</param>
internal abstract class RequestRoute(RequestKey key, Type handlerType)
{
    public RequestKey Key { get; } = key;

    public Type HandlerType { get; } = handlerType;

    /// <summary>The full name of the request type, as a metric carries it. Two requests can share a short name.</summary>
    public string RequestName => field ??= Key.Request.ToString();

    /// <summary>Passes the success type of the response to <paramref name="visitor"/>.</summary>
    public abstract TOut AcceptResponseType<TOut>(IResultTypeVisitor<TOut> visitor);
}

/// <summary>The runtime type of a request and its response type.</summary>
internal readonly record struct RequestKey(Type Request, Type Response);

/// <summary>A route the sender can call knowing only the response type.</summary>
internal abstract class RequestRoute<TResponse>(RequestKey key, Type handlerType) : RequestRoute(key, handlerType)
    where TResponse : IResultFactory<TResponse>
{
    public sealed override TOut AcceptResponseType<TOut>(IResultTypeVisitor<TOut> visitor) =>
        TResponse.AcceptType(visitor);

    /// <summary>Runs the validators, the behaviors, and the handler.</summary>
    public abstract ValueTask<TResponse> SendAsync(
        IBaseRequest request,
        IServiceProvider services,
        CancellationToken cancellationToken
    );
}

/// <summary>The pipeline of one request type.</summary>
internal abstract class RequestRoute<TRequest, TResponse>(Type handlerType)
    : RequestRoute<TResponse>(new RequestKey(typeof(TRequest), typeof(TResponse)), handlerType)
    where TRequest : IBaseRequest
    where TResponse : IResultFactory<TResponse>
{
    /// <summary>Runs the handler alone.</summary>
    public abstract ValueTask<TResponse> HandleAsync(
        TRequest request,
        IServiceProvider services,
        CancellationToken cancellationToken
    );

    public sealed override ValueTask<TResponse> SendAsync(
        IBaseRequest request,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        return _RunAsync(
            (TRequest)request,
            _GetAll<IValidator<TRequest>>(services),
            _GetAll<IRequestBehavior>(services),
            services,
            cancellationToken
        );
    }

    /// <summary>Runs the validators first, so that they run once whatever a behavior does with the rest.</summary>
    private ValueTask<TResponse> _RunAsync(
        TRequest request,
        IValidator<TRequest>[] validators,
        IRequestBehavior[] behaviors,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        return validators.Length == 0
            ? _InvokeAsync(request, behaviors, services, cancellationToken)
            : _ValidateAndInvokeAsync(request, validators, behaviors, services, cancellationToken);
    }

    // The container keeps the array when every service in it is a singleton or scoped and registered by its type, so
    // asking again is free. With a transient or an instance among them it builds a new array each time.
    private static T[] _GetAll<T>(IServiceProvider services)
    {
        var all = services.GetServices<T>();

        return all as T[] ?? [.. all];
    }

    private ValueTask<TResponse> _InvokeAsync(
        TRequest request,
        IRequestBehavior[] behaviors,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        return behaviors.Length == 0
            ? HandleAsync(request, services, cancellationToken)
            : new RequestNext<TRequest, TResponse>(this, behaviors, 0, services).Invoke(request, cancellationToken);
    }

    private async ValueTask<TResponse> _ValidateAndInvokeAsync(
        TRequest request,
        IValidator<TRequest>[] validators,
        IRequestBehavior[] behaviors,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var error = await RequestValidation
            .FindErrorAsync(request, validators, services, cancellationToken)
            .ConfigureAwait(false);

        if (error is not null)
        {
            return TResponse.Failure(error);
        }

        return await _InvokeAsync(request, behaviors, services, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The route of an <see cref="IRequest{TResponse}"/>.</summary>
internal sealed class ResponseRoute<TRequest, TResponse>(Type handlerType)
    : RequestRoute<TRequest, TResponse>(handlerType)
    where TRequest : IRequest<TResponse>
    where TResponse : IResultFactory<TResponse>
{
    public override ValueTask<TResponse> HandleAsync(
        TRequest request,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        return services
            .GetRequiredService<IRequestHandler<TRequest, TResponse>>()
            .HandleAsync(request, cancellationToken);
    }
}

/// <summary>Ends in a delegate instead of a handler, for the test of one behavior.</summary>
internal sealed class DelegateRoute<TRequest, TResponse>(
    Func<TRequest, CancellationToken, ValueTask<TResponse>> handler
) : RequestRoute<TRequest, TResponse>(handler.GetType())
    where TRequest : IBaseRequest
    where TResponse : IResultFactory<TResponse>
{
    public override ValueTask<TResponse> HandleAsync(
        TRequest request,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        return handler(request, cancellationToken);
    }
}
