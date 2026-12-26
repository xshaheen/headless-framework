// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Context;
using Headless.Mediator.Behaviors;
using Headless.Mediator.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Mediator;

/// <summary>Registers request handlers and the logging behaviors.</summary>
[PublicAPI]
public static class SetupMediator
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the handler of a request that returns nothing, and <see cref="ISender"/>. The module generated for a
        /// project calls it for every handler of the project. Call it yourself only for a project without a module.
        /// </summary>
        /// <remarks>
        /// The handler is scoped. An <see cref="IRequestHandler{TRequest}"/> that is already registered stays, and one
        /// registered later takes its place, which is how a test replaces a handler.
        /// </remarks>
        /// <typeparam name="TRequest">The request.</typeparam>
        /// <typeparam name="THandler">The class that handles it.</typeparam>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">Another class was added as the handler of the request.</exception>
        public IServiceCollection AddRequestHandler<
            TRequest,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler
        >()
            where TRequest : IRequest
            where THandler : class, IRequestHandler<TRequest>
        {
            Argument.IsNotNull(services);

            if (services._AddRoute(new NoResponseRoute<TRequest>(typeof(THandler))))
            {
                services.TryAddScoped<IRequestHandler<TRequest>, THandler>();
            }

            return services;
        }

        /// <summary>
        /// Registers the handler of a request that returns a <typeparamref name="TResponse"/>, and <see cref="ISender"/>.
        /// The module generated for a project calls it for every handler of the project. Call it yourself only for a
        /// project without a module.
        /// </summary>
        /// <remarks>
        /// The handler is scoped. An <see cref="IRequestHandler{TRequest, TResponse}"/> that is already registered stays,
        /// and one registered later takes its place, which is how a test replaces a handler.
        /// </remarks>
        /// <typeparam name="TRequest">The request.</typeparam>
        /// <typeparam name="TResponse">What the handler returns.</typeparam>
        /// <typeparam name="THandler">The class that handles it.</typeparam>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">Another class was added as the handler of the request.</exception>
        public IServiceCollection AddRequestHandler<
            TRequest,
            TResponse,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler
        >()
            where TRequest : IRequest<TResponse>
            where THandler : class, IRequestHandler<TRequest, TResponse>
        {
            Argument.IsNotNull(services);

            if (services._AddRoute(new ResponseRoute<TRequest, TResponse>(typeof(THandler))))
            {
                services.TryAddScoped<IRequestHandler<TRequest, TResponse>, THandler>();
            }

            return services;
        }

        /// <summary>Adds the request, response, and slow-request logging behaviors.</summary>
        /// <remarks>
        /// They log the ID of the registered <see cref="ICurrentUser"/>, and none when the host registers none.
        /// Registration is idempotent. The Debug entries carry the whole request and response only in the Development
        /// environment.
        /// </remarks>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        public IServiceCollection AddMediatorLoggingBehaviors()
        {
            Argument.IsNotNull(services);

            services.AddMediatorRequestResponseLoggingBehaviors();
            services.AddMediatorSlowRequestsLoggingBehaviors();

            return services;
        }

        /// <summary>Adds the request and response logging behaviors.</summary>
        /// <remarks>
        /// They log the ID of the registered <see cref="ICurrentUser"/>, and none when the host registers none.
        /// Registration is idempotent. The Debug entries carry the whole request and response only in the Development
        /// environment.
        /// </remarks>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        public IServiceCollection AddMediatorRequestResponseLoggingBehaviors()
        {
            Argument.IsNotNull(services);

            services.AddRequestSender();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestBehavior, RequestLoggingBehavior>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestBehavior, ResponseLoggingBehavior>());

            return services;
        }

        /// <summary>Adds the behavior that warns about a request that takes a second or longer.</summary>
        /// <remarks>
        /// It logs the ID of the registered <see cref="ICurrentUser"/>, and none when the host registers none.
        /// Registration is idempotent. Its Debug entry with the whole request and response is written only in the
        /// Development environment.
        /// </remarks>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        public IServiceCollection AddMediatorSlowRequestsLoggingBehaviors()
        {
            Argument.IsNotNull(services);

            services.AddRequestSender();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRequestBehavior, CriticalRequestLoggingBehavior>());

            return services;
        }

        // Returns false when the same class was added before.
        private bool _AddRoute(RequestRoute route)
        {
            foreach (var descriptor in services)
            {
                if (
                    descriptor.ServiceType != typeof(RequestRoute)
                    || descriptor.ImplementationInstance is not RequestRoute added
                    || added.Key != route.Key
                )
                {
                    continue;
                }

                return added.HandlerType == route.HandlerType
                    ? false
                    : throw new InvalidOperationException(
                        $"The request '{route.Key.Request}' has two handlers, '{added.HandlerType}' and "
                            + $"'{route.HandlerType}'. A request has one handler: delete one of them, or give it a "
                            + "request of its own."
                    );
            }

            services.AddRequestSender();
            services.AddSingleton(route);

            return true;
        }

        // Every entry point of the mediator calls it, not only the one that adds a handler. A host that forgot its module
        // then gets the exception that names the request, instead of one about a missing ISender.
        internal IServiceCollection AddRequestSender()
        {
            MediatorPayloadLogging.Register(services);
            services.TryAddSingleton<RequestRoutes>();
            services.TryAddScoped<ISender, Sender>();

            return services;
        }
    }
}
