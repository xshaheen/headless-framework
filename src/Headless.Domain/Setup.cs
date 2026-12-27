// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Domain;

/// <summary>Registers the domain event dispatcher and the handlers it runs.</summary>
[PublicAPI]
public static class SetupDomainEventDispatcher
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the in-process <see cref="IDomainEventDispatcher"/>, which runs the registered
        /// <see cref="IDomainEventHandler{TPayload}"/> classes. Registering a handler registers it too.
        /// </summary>
        /// <remarks>
        /// The dispatcher is scoped, so handlers share the caller's scope and its database context. An
        /// <see cref="IDomainEventDispatcher"/> that is already registered stays.
        /// </remarks>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        public IServiceCollection AddHeadlessDomainEventDispatcher()
        {
            Argument.IsNotNull(services);

            services.TryAddSingleton<DomainEventHandlerTypes>();
            services.TryAddSingleton<DomainEventRoutes>();
            services.TryAddScoped<IDomainEventDispatcher, ServiceProviderDomainEventDispatcher>();

            return services;
        }

        /// <summary>
        /// Registers a handler of one domain event, and the dispatcher that runs it. The module generated for a project
        /// calls it for every handler of the project. Call it yourself only for a project without a module.
        /// </summary>
        /// <remarks>
        /// The handler is scoped. A registration that already names the class, such as
        /// <c>AddSingleton&lt;IDomainEventHandler&lt;TPayload&gt;, THandler&gt;(factory)</c>, stays and is the one used.
        /// The class runs once for each event, however often it is registered. Registering it only as a plain
        /// <see cref="IDomainEventHandler{TPayload}"/> service gives the dispatcher no route to it, and the first event it
        /// should handle throws, unless the host also has a handler of every event.
        /// </remarks>
        /// <typeparam name="TPayload">The exact type of the event.</typeparam>
        /// <typeparam name="THandler">The class that handles it.</typeparam>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        public IServiceCollection AddDomainEventHandler<
            TPayload,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler
        >()
            where TPayload : class
            where THandler : class, IDomainEventHandler<TPayload>
        {
            Argument.IsNotNull(services);

            services.AddHeadlessDomainEventDispatcher();
            services.AddSingleton(new RegisteredDomainEventHandler(typeof(THandler)));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<DomainEventRoute, DomainEventRoute<TPayload>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IDomainEventHandler<TPayload>, THandler>());

            return services;
        }

        /// <summary>
        /// Registers a handler of every domain event, such as <c>typeof(EventLog&lt;&gt;)</c> for a class
        /// <c>EventLog&lt;T&gt; : IDomainEventHandler&lt;T&gt;</c>, and the dispatcher that runs it. The module generated
        /// for a project calls it for every such handler of the project.
        /// </summary>
        /// <remarks>
        /// Every saved entity that emits domain events then raises its lifecycle events, and every save that raises an event
        /// opens a transaction. A handler whose type parameter has more constraints than <see langword="class"/> skips the events
        /// that do not satisfy them.
        /// </remarks>
        /// <param name="handlerType">
        /// The generic type definition. It has one type parameter and implements <see cref="IDomainEventHandler{TPayload}"/>
        /// of that parameter.
        /// </param>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="handlerType"/> does not handle every event.</exception>
        public IServiceCollection AddDomainEventHandler(
            [DynamicallyAccessedMembers(
                DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.Interfaces
            )]
                Type handlerType
        )
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(handlerType);

            if (!_HandlesEveryPayload(handlerType))
            {
                throw new ArgumentException(
                    $"'{handlerType}' does not handle every domain event. Pass the generic type definition of a class with "
                        + "one type parameter T that implements IDomainEventHandler<T>, such as typeof(EventLog<>). Register "
                        + "a handler of one event with services.AddDomainEventHandler<TPayload, THandler>().",
                    nameof(handlerType)
                );
            }

            services.AddHeadlessDomainEventDispatcher();
            services.AddSingleton(new RegisteredDomainEventHandler(handlerType));
            services.TryAddEnumerable(ServiceDescriptor.Scoped(typeof(IDomainEventHandler<>), handlerType));

            return services;
        }
    }

    private static bool _HandlesEveryPayload(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type handlerType
    )
    {
        return handlerType is { IsGenericTypeDefinition: true, IsAbstract: false }
            && handlerType.GetGenericArguments() is [var payload]
            && handlerType
                .GetInterfaces()
                .Any(contract =>
                    contract.IsGenericType
                    && contract.GetGenericTypeDefinition() == typeof(IDomainEventHandler<>)
                    && contract.GenericTypeArguments[0] == payload
                );
    }
}
