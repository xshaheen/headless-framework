// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Mediator.Benchmarks;

/// <summary>
/// Everything that names a mediator type: the requests, their handlers, the behavior, and the registration. A scoped
/// handler and scoped behaviors match what an application registers, and one scope stands for one request.
/// </summary>
internal sealed class MediatorWorkload : IAsyncDisposable
{
    private static readonly GetOrder _GetOrder = new(1);
    private static readonly CountOrders _CountOrders = new(1);
    private static readonly ArchiveOrder _ArchiveOrder = new(1);

    private readonly ServiceProvider _provider;
    private readonly AsyncServiceScope _scope;
    private readonly ISender _sender;

    private MediatorWorkload(ServiceProvider provider)
    {
        _provider = provider;
        _scope = provider.CreateAsyncScope();
        _sender = _scope.ServiceProvider.GetRequiredService<ISender>();
    }

    public static MediatorWorkload Create(int behaviors)
    {
        var services = new ServiceCollection();
        services.AddMediator(options => options.ServiceLifetime = ServiceLifetime.Scoped);

        for (var i = 0; i < behaviors; i++)
        {
            services.AddScoped(typeof(IPipelineBehavior<,>), typeof(PassThroughBehavior<,>));
        }

        return new MediatorWorkload(services.BuildServiceProvider());
    }

    public ValueTask<OrderView> SendForReferenceAsync()
    {
        return _sender.Send(_GetOrder, CancellationToken.None);
    }

    public ValueTask<Result<int>> SendForStructAsync()
    {
        return _sender.Send(_CountOrders, CancellationToken.None);
    }

    public ValueTask SendWithoutResponseAsync()
    {
        var send = _sender.Send(_ArchiveOrder, CancellationToken.None);

        // Not an async method: a state machine here would be measured as part of the send.
        if (!send.IsCompletedSuccessfully)
        {
            return new ValueTask(send.AsTask());
        }

        _ = send.Result;

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _scope.DisposeAsync().ConfigureAwait(false);
        await _provider.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed record GetOrder(int Id) : IRequest<OrderView>;

internal sealed record CountOrders(int CustomerId) : IRequest<Result<int>>;

internal sealed record ArchiveOrder(int Id) : IRequest;

internal sealed class GetOrderHandler : IRequestHandler<GetOrder, OrderView>
{
    private static readonly OrderView _View = new(1);

    public ValueTask<OrderView> Handle(GetOrder request, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult(_View);
    }
}

internal sealed class CountOrdersHandler : IRequestHandler<CountOrders, Result<int>>
{
    public ValueTask<Result<int>> Handle(CountOrders request, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<Result<int>>(42);
    }
}

internal sealed class ArchiveOrderHandler : IRequestHandler<ArchiveOrder>
{
    public ValueTask<Unit> Handle(ArchiveOrder request, CancellationToken cancellationToken)
    {
        return Unit.ValueTask;
    }
}

internal sealed class PassThroughBehavior<TMessage, TResponse> : IPipelineBehavior<TMessage, TResponse>
    where TMessage : IMessage
{
    public ValueTask<TResponse> Handle(
        TMessage message,
        MessageHandlerDelegate<TMessage, TResponse> next,
        CancellationToken cancellationToken
    )
    {
        return next(message, cancellationToken);
    }
}
