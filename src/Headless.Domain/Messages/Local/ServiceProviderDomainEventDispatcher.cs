// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Domain;

/// <summary>Dispatches to the handlers in the caller's scope, through the route of the payload's exact type.</summary>
internal sealed class ServiceProviderDomainEventDispatcher(IServiceProvider services, DomainEventRoutes routes)
    : IDomainEventDispatcher
{
    public ValueTask DispatchAsync<TPayload>(
        EventContext<TPayload> context,
        CancellationToken cancellationToken = default
    )
        where TPayload : class
    {
        Argument.IsNotNull(context);

        var route = routes.Find(context.Payload.GetType());

        if (route is null)
        {
            return ValueTask.CompletedTask;
        }

        if (route is DomainEventRoute<TPayload> typed)
        {
            return typed.DispatchAsync(context, services, cancellationToken);
        }

        var untyped =
            context as EventContext<object>
            ?? new(context.Payload, context.EventId, context.CorrelationId, context.CausationId, context.TenantId);

        return route.DispatchObjectAsync(untyped, services, cancellationToken);
    }

    /// <summary>Whether dispatching a payload of <paramref name="payloadType"/> would run a handler.</summary>
    /// <remarks>
    /// The save pipeline asks it for every pending event, to skip the event and its transaction when nobody observes it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The container holds a handler of the payload that no route covers.</exception>
    internal bool HasHandler(Type payloadType) => routes.Find(payloadType) is not null;
}
