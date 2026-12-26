// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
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
}

/// <summary>The runtime type of a request and its response type.</summary>
internal readonly record struct RequestKey(Type Request, Type Response);

/// <summary>A route the sender can call knowing only the response type.</summary>
internal abstract class RequestRoute<TResponse>(RequestKey key, Type handlerType) : RequestRoute(key, handlerType)
{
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
        return RunAsync(
            (TRequest)request,
            GetAll<IValidator<TRequest>>(services),
            GetAll<IRequestBehavior>(services),
            services,
            cancellationToken
        );
    }

    /// <summary>Runs the validators first, so that they run once whatever a behavior does with the rest.</summary>
    protected ValueTask<TResponse> RunAsync(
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
    protected static T[] GetAll<T>(IServiceProvider services)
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
        await RequestValidation
            .ThrowIfInvalidAsync(request, validators, services, cancellationToken)
            .ConfigureAwait(false);

        return await _InvokeAsync(request, behaviors, services, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The route of an <see cref="IRequest{TResponse}"/>.</summary>
internal sealed class ResponseRoute<TRequest, TResponse>(Type handlerType)
    : RequestRoute<TRequest, TResponse>(handlerType)
    where TRequest : IRequest<TResponse>
{
    public override ValueTask<TResponse> HandleAsync(
        TRequest request,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        return services.GetRequiredService<IRequestHandler<TRequest, TResponse>>().Handle(request, cancellationToken);
    }
}

/// <summary>A route the sender can call for an <see cref="IRequest"/> without knowing its type.</summary>
internal interface INoResponseRoute
{
    ValueTask SendAsync(IRequest request, IServiceProvider services, CancellationToken cancellationToken);
}

/// <summary>The route of an <see cref="IRequest"/>.</summary>
internal sealed class NoResponseRoute<TRequest>(Type handlerType)
    : RequestRoute<TRequest, NoResponse>(handlerType),
        INoResponseRoute
    where TRequest : IRequest
{
    public ValueTask SendAsync(IRequest request, IServiceProvider services, CancellationToken cancellationToken)
    {
        var typed = (TRequest)request;
        var validators = GetAll<IValidator<TRequest>>(services);
        var behaviors = GetAll<IRequestBehavior>(services);

        // With nothing around the handler its own task is the answer, so a handler that waits costs no second one.
        if (validators.Length == 0 && behaviors.Length == 0)
        {
            return _Handler(services).Handle(typed, cancellationToken);
        }

        var sent = RunAsync(typed, validators, behaviors, services, cancellationToken);

        if (!sent.IsCompletedSuccessfully)
        {
            return _DiscardAsync(sent);
        }

        _ = sent.Result;

        return ValueTask.CompletedTask;
    }

    public override ValueTask<NoResponse> HandleAsync(
        TRequest request,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        var handled = _Handler(services).Handle(request, cancellationToken);

        if (!handled.IsCompletedSuccessfully)
        {
            return _CompleteAsync(handled);
        }

        // A pooled task source is given back only when its result is read.
#pragma warning disable CA1849 // The task finished above, so reading it does not block.
        handled.GetAwaiter().GetResult();
#pragma warning restore CA1849

        return ValueTask.FromResult(default(NoResponse));
    }

    private static IRequestHandler<TRequest> _Handler(IServiceProvider services) =>
        services.GetRequiredService<IRequestHandler<TRequest>>();

    private static async ValueTask<NoResponse> _CompleteAsync(ValueTask handled)
    {
        await handled.ConfigureAwait(false);

        return default;
    }

    private static async ValueTask _DiscardAsync(ValueTask<NoResponse> sent)
    {
        await sent.ConfigureAwait(false);
    }
}

/// <summary>Ends in a delegate instead of a handler, for the test of one behavior.</summary>
internal sealed class DelegateRoute<TRequest, TResponse>(
    Func<TRequest, CancellationToken, ValueTask<TResponse>> handler
) : RequestRoute<TRequest, TResponse>(handler.GetType())
    where TRequest : IBaseRequest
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
