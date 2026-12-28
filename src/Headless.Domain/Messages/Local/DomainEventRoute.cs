// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Domain;

/// <summary>
/// The way from one payload type to its handlers. It is closed over the payload where a handler is registered, so a
/// dispatch that knows the payload only as an object needs no reflection.
/// </summary>
internal abstract class DomainEventRoute
{
    /// <summary>The exact runtime type the route serves.</summary>
    public abstract Type PayloadType { get; }

    /// <summary>Whether the container holds a handler of the payload, closed or through an open generic.</summary>
    public abstract bool HasHandler(IServiceProviderIsService services);

    /// <summary>Runs the handlers of a payload that the caller knows only as an object.</summary>
    public abstract ValueTask DispatchObjectAsync(
        EventContext<object> context,
        IServiceProvider services,
        CancellationToken cancellationToken
    );
}

/// <summary>The route of one payload type. The container creates one per payload, so its order belongs to one host.</summary>
internal sealed class DomainEventRoute<TPayload>(DomainEventHandlerTypes handlerTypes) : DomainEventRoute
    where TPayload : class
{
    private HandlerOrder? _order;

    public override Type PayloadType => typeof(TPayload);

    public override bool HasHandler(IServiceProviderIsService services) =>
        services.IsService(typeof(IDomainEventHandler<TPayload>));

    // The new envelope is only a typed view: it keeps the captured identity.
    public override ValueTask DispatchObjectAsync(
        EventContext<object> context,
        IServiceProvider services,
        CancellationToken cancellationToken
    ) =>
        DispatchAsync(
            new EventContext<TPayload>(
                (TPayload)context.Payload,
                context.EventId,
                context.CorrelationId,
                context.CausationId,
                context.TenantId
            ),
            services,
            cancellationToken
        );

    /// <summary>Runs the handlers in order, and each registered class once. A failed handler does not stop the ones after it.</summary>
    public async ValueTask DispatchAsync(
        EventContext<TPayload> context,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        using var emissionScope = EventEmissionScope.Begin(context);

        // The container's own array: it is kept for the scope when every handler is scoped or a singleton.
        var handlers = services.GetServices<IDomainEventHandler<TPayload>>().AsArray();
        List<Exception>? exceptions = null;

        foreach (var index in _GetOrder(handlers))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                if (exceptions is not null)
                {
                    _ThrowOriginalExceptions(exceptions);
                }

                cancellationToken.ThrowIfCancellationRequested();
            }

            try
            {
                await handlers[index].HandleAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (TargetInvocationException e)
            {
                // A handler that itself threw a TargetInvocationException is unwrapped to its inner
                // exception; fall back to the wrapper when the inner is null (defensive — InnerException is nullable).
                (exceptions ??= []).Add(e.InnerException ?? e);
            }
            catch (Exception e)
            {
                (exceptions ??= []).Add(e);
            }
        }

        if (exceptions is not null)
        {
            _ThrowOriginalExceptions(exceptions);
        }
    }

    /// <summary>
    /// The positions to run, computed once. A registration by factory may return another class the next time, so the
    /// order is kept only while the handlers have the same types.
    /// </summary>
    private int[] _GetOrder(IDomainEventHandler<TPayload>[] handlers)
    {
        var order = _order;

        if (order is null || !order.IsOf(handlers))
        {
            _order = order = HandlerOrder.Create(handlers, handlerTypes);
        }

        return order.Positions;
    }

    private static void _ThrowOriginalExceptions(List<Exception> exceptions)
    {
        if (exceptions.Count == 1)
        {
            exceptions[0].ReThrow();
        }

        throw new AggregateException(
            "More than one error has occurred while triggering the event: " + typeof(TPayload),
            exceptions
        );
    }

    /// <summary>Which of the registered handlers run, and in which order.</summary>
    /// <param name="types">The class of every registered handler, in registration order.</param>
    /// <param name="positions">The positions in that list to run, first to last.</param>
    private sealed class HandlerOrder(Type[] types, int[] positions)
    {
        public int[] Positions { get; } = positions;

        public static HandlerOrder Create(
            IDomainEventHandler<TPayload>[] handlers,
            DomainEventHandlerTypes handlerTypes
        )
        {
            var types = Array.ConvertAll(handlers, static handler => handler.GetType());

            // A class registered twice, by hand and by its module, runs once. The last registration wins, as it does for
            // every single service, so a test can replace a handler with an instance of its own.
            var positions = Enumerable
                .Range(0, types.Length)
                .Reverse()
                .DistinctBy(position => handlerTypes.IsRegistered(types[position]) ? (object)types[position] : position)
                .OrderBy(position => types[position], handlerTypes)
                .ThenBy(position => position);

            return new HandlerOrder(types, [.. positions]);
        }

        public bool IsOf(IDomainEventHandler<TPayload>[] handlers)
        {
            if (handlers.Length != types.Length)
            {
                return false;
            }

            for (var i = 0; i < handlers.Length; i++)
            {
                if (handlers[i].GetType() != types[i])
                {
                    return false;
                }
            }

            return true;
        }
    }
}
