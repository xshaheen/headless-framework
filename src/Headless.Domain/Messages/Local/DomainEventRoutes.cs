// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Domain;

/// <summary>Finds the route of a payload type. One instance serves the whole host.</summary>
internal sealed class DomainEventRoutes
{
    // A null route is the answer that nothing handles the payload. Registrations are fixed once the container is built,
    // so each answer is final.
    private readonly ConcurrentDictionary<Type, DomainEventRoute?> _routes = new();
    private readonly IServiceProviderIsService _services;
    private readonly DomainEventHandlerTypes _handlerTypes;

    public DomainEventRoutes(
        IEnumerable<DomainEventRoute> routes,
        IServiceProviderIsService services,
        DomainEventHandlerTypes handlerTypes
    )
    {
        _services = services;
        _handlerTypes = handlerTypes;

        foreach (var route in routes)
        {
            // Code that removed the handlers of a payload left its route behind.
            _routes[route.PayloadType] = route.HasHandler(services) ? route : null;
        }
    }

    /// <summary>
    /// The route of the exact type <paramref name="payloadType"/>, or <see langword="null"/> when nothing handles it.
    /// </summary>
    /// <exception cref="ArgumentException">The payload is a struct, which no handler can handle.</exception>
    /// <exception cref="InvalidOperationException">The container holds a handler of the payload that no route covers.</exception>
    public DomainEventRoute? Find(Type payloadType) =>
        _routes.GetOrAdd(payloadType, static (type, routes) => routes._FindUncovered(type), this);

    // Reached once for each payload that no registration names: nothing handles it, a handler of every payload does, or
    // its handler was registered behind the dispatcher's back.
    private DomainEventRoute? _FindUncovered(Type payloadType)
    {
        if (payloadType.IsValueType)
        {
            throw new ArgumentException(
                $"The domain event '{payloadType}' is a struct. Declare it as a class or a record class.",
                nameof(payloadType)
            );
        }

        // Naming one closed route makes an ahead-of-time build keep the code that every reference type shares.
        var route =
            payloadType == typeof(object)
                ? new DomainEventRoute<object>(_handlerTypes)
                : RuntimeGenericType.Create<DomainEventRoute>(typeof(DomainEventRoute<>), payloadType, _handlerTypes);

        if (!route.HasHandler(_services))
        {
            return null;
        }

        return _handlerTypes.CoverEveryPayload
            ? route
            : throw new InvalidOperationException(
                $"The container holds a handler of the domain event '{payloadType}' that the dispatcher has no route to, "
                    + "because it was registered as a plain service. Add the module of the handler's project with "
                    + "services.AddModule<AppModule>(), or register the handler with "
                    + "services.AddDomainEventHandler<TPayload, THandler>(). A handler of every event is "
                    + "registered with services.AddDomainEventHandler(typeof(THandler<>))."
            );
    }
}
