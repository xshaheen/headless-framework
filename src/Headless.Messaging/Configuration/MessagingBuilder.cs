// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Reflection;
using Headless.Checks;
using Headless.DistributedLocks;
using Headless.Messaging.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Messaging;

/// <summary>
/// Provides a fluent API for fine-grained configuration of messaging services within a dependency injection container.
/// This builder allows registration of middleware and other messaging extensions.
/// </summary>
/// <remarks>
/// The <see cref="MessagingBuilder"/> is typically obtained through the <c>AddHeadlessMessaging()</c> extension method on <see cref="IServiceCollection"/>,
/// enabling a fluent configuration experience for messaging setup. All builder methods return the builder instance to support method chaining.
/// </remarks>
/// <remarks>
/// Initializes a new instance of the <see cref="MessagingBuilder"/> class with the specified service collection.
/// </remarks>
/// <param name="services">The <see cref="IServiceCollection"/> where messaging services are being configured.</param>
[PublicAPI]
public sealed class MessagingBuilder(IServiceCollection services)
{
    /// <summary>
    /// Gets the <see cref="IServiceCollection"/> where messaging services are registered and configured.
    /// </summary>
    /// <remarks>
    /// This collection is used by all builder methods to register necessary services, middleware, and extensions
    /// in the application's dependency injection container.
    /// </remarks>
    public IServiceCollection Services { get; } = services;

    /// <summary>Registers publish middleware that intercepts every publish operation on the bus lane.</summary>
    /// <typeparam name="T">
    /// The middleware implementation type. Must implement <see cref="IPublishMiddleware{TContext}"/> with a
    /// context type that derives from <see cref="PublishContext"/>.
    /// </typeparam>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    public MiddlewareRegistration AddBusPublishMiddleware<T>()
        where T : class => _AddLaneMiddleware<T>(MiddlewareDirection.Publish, MessageLane.Bus);

    /// <summary>Registers consume middleware that intercepts every consume operation on the bus lane.</summary>
    /// <typeparam name="T">
    /// The middleware implementation type. Must implement <see cref="IConsumeMiddleware{TContext}"/> with a
    /// context type that derives from <see cref="ConsumeContext"/>.
    /// </typeparam>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    public MiddlewareRegistration AddBusConsumeMiddleware<T>()
        where T : class => _AddLaneMiddleware<T>(MiddlewareDirection.Consume, MessageLane.Bus);

    /// <summary>Registers publish middleware that intercepts every publish operation on the queue lane.</summary>
    /// <typeparam name="T">
    /// The middleware implementation type. Must implement <see cref="IPublishMiddleware{TContext}"/> with a
    /// context type that derives from <see cref="PublishContext"/>.
    /// </typeparam>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    /// <remarks>
    /// A middleware type registered through both this method and <see cref="AddBusPublishMiddleware{T}"/> is resolved
    /// from one scoped registration and runs on both lanes.
    /// </remarks>
    public MiddlewareRegistration AddQueuePublishMiddleware<T>()
        where T : class => _AddLaneMiddleware<T>(MiddlewareDirection.Publish, MessageLane.Queue);

    /// <summary>Registers consume middleware that intercepts every consume operation on the queue lane.</summary>
    /// <typeparam name="T">
    /// The middleware implementation type. Must implement <see cref="IConsumeMiddleware{TContext}"/> with a
    /// context type that derives from <see cref="ConsumeContext"/>.
    /// </typeparam>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    /// <remarks>
    /// A middleware type registered through both this method and <see cref="AddBusConsumeMiddleware{T}"/> is resolved
    /// from one scoped registration and runs on both lanes.
    /// </remarks>
    public MiddlewareRegistration AddQueueConsumeMiddleware<T>()
        where T : class => _AddLaneMiddleware<T>(MiddlewareDirection.Consume, MessageLane.Queue);

    // Lane-wide middleware for every message type: the one shape the four public lane methods share, so a change to
    // how a middleware's context type is discovered lands in one place.
    private MiddlewareRegistration _AddLaneMiddleware<T>(MiddlewareDirection direction, MessageLane lane)
        where T : class
    {
        var (middlewareDefinition, baseContextType) =
            direction is MiddlewareDirection.Publish
                ? (typeof(IPublishMiddleware<>), typeof(PublishContext))
                : (typeof(IConsumeMiddleware<>), typeof(ConsumeContext));
        var (serviceType, contextType) = _GetMiddlewareServiceType(typeof(T), middlewareDefinition, baseContextType);

        return _AddMiddleware<T>(direction, MiddlewareScope.Bus, serviceType, contextType, messageType: null, lane);
    }

    /// <summary>Registers publish middleware that intercepts publish operations for a specific message type.</summary>
    /// <typeparam name="TMiddleware">The middleware implementation type.</typeparam>
    /// <typeparam name="TMessage">The message type whose publish pipeline this middleware targets.</typeparam>
    /// <param name="lane">The message lane this middleware targets.</param>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    public MiddlewareRegistration AddPublishMiddlewareFor<TMiddleware, TMessage>(MessageLane lane)
        where TMiddleware : class, IPublishMiddleware<PublishContext<TMessage>>
    {
        var contextType = typeof(PublishContext<TMessage>);
        var serviceType = typeof(IPublishMiddleware<PublishContext<TMessage>>);

        return _AddMiddleware<TMiddleware>(
            MiddlewareDirection.Publish,
            MiddlewareScope.Message,
            serviceType,
            contextType,
            typeof(TMessage),
            lane
        );
    }

    /// <summary>Registers consume middleware that intercepts consume operations for a specific message type.</summary>
    /// <typeparam name="TMiddleware">The middleware implementation type.</typeparam>
    /// <typeparam name="TMessage">The message type whose consume pipeline this middleware targets.</typeparam>
    /// <param name="lane">The message lane this middleware targets.</param>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    /// <remarks>
    /// The middleware runs for every consumer of <typeparamref name="TMessage"/> on <paramref name="lane"/>. To run
    /// middleware for one consumer only, attach it with <c>Tune(identity, consumer =&gt; consumer.UseMiddleware&lt;T&gt;())</c>.
    /// </remarks>
    public MiddlewareRegistration AddConsumeMiddlewareFor<TMiddleware, TMessage>(MessageLane lane)
        where TMiddleware : class, IConsumeMiddleware<ConsumeContext<TMessage>>
        where TMessage : class
    {
        var contextType = typeof(ConsumeContext<TMessage>);
        var serviceType = typeof(IConsumeMiddleware<ConsumeContext<TMessage>>);

        return _AddMiddleware<TMiddleware>(
            MiddlewareDirection.Consume,
            MiddlewareScope.Message,
            serviceType,
            contextType,
            typeof(TMessage),
            lane
        );
    }

    /// <summary>Registers batch middleware that wraps every batch consumer call on the bus lane.</summary>
    /// <typeparam name="T">The middleware implementation type.</typeparam>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    /// <remarks>
    /// Batch middleware runs once per batch. Per-message consume middleware does not run for a batch consumer, so a
    /// concern registered through <see cref="AddBusConsumeMiddleware{T}"/> that must also cover batches needs a batch
    /// middleware registered here.
    /// </remarks>
    public MiddlewareRegistration AddBusConsumeBatchMiddleware<T>()
        where T : class, IConsumeBatchMiddleware<ConsumeBatchContext> => _AddLaneBatchMiddleware<T>(MessageLane.Bus);

    /// <summary>Registers batch middleware that wraps every batch consumer call on the queue lane.</summary>
    /// <typeparam name="T">The middleware implementation type.</typeparam>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    /// <remarks>
    /// A middleware type registered through both this method and <see cref="AddBusConsumeBatchMiddleware{T}"/> is
    /// resolved from one scoped registration and runs on both lanes.
    /// </remarks>
    public MiddlewareRegistration AddQueueConsumeBatchMiddleware<T>()
        where T : class, IConsumeBatchMiddleware<ConsumeBatchContext> => _AddLaneBatchMiddleware<T>(MessageLane.Queue);

    // The constraint already pins the untyped context, so unlike per-message middleware there is no context type to
    // discover, and a typed batch middleware cannot be registered lane-wide by mistake.
    private MiddlewareRegistration _AddLaneBatchMiddleware<T>(MessageLane lane)
        where T : class, IConsumeBatchMiddleware<ConsumeBatchContext>
    {
        return _AddMiddleware<T>(
            MiddlewareDirection.ConsumeBatch,
            MiddlewareScope.Bus,
            typeof(IConsumeBatchMiddleware<ConsumeBatchContext>),
            typeof(ConsumeBatchContext),
            messageType: null,
            lane
        );
    }

    /// <summary>Registers batch middleware that wraps batch consumer calls for a specific message type.</summary>
    /// <typeparam name="TMiddleware">The middleware implementation type.</typeparam>
    /// <typeparam name="TMessage">The message type whose batch consumers this middleware wraps.</typeparam>
    /// <param name="lane">The message lane this middleware targets.</param>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    /// <remarks>
    /// The middleware runs once per batch for every batch consumer of <typeparamref name="TMessage"/> on
    /// <paramref name="lane"/>, after the lane-wide batch middleware.
    /// </remarks>
    public MiddlewareRegistration AddConsumeBatchMiddlewareFor<TMiddleware, TMessage>(MessageLane lane)
        where TMiddleware : class, IConsumeBatchMiddleware<ConsumeBatchContext<TMessage>>
        where TMessage : class
    {
        return _AddMiddleware<TMiddleware>(
            MiddlewareDirection.ConsumeBatch,
            MiddlewareScope.Message,
            typeof(IConsumeBatchMiddleware<ConsumeBatchContext<TMessage>>),
            typeof(ConsumeBatchContext<TMessage>),
            typeof(TMessage),
            lane
        );
    }

    /// <summary>Registers receive middleware that intercepts every inbound delivery before deserialization, on both lanes.</summary>
    /// <typeparam name="T">The middleware implementation type.</typeparam>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    /// <remarks>
    /// Global receive middleware is lane-agnostic: the descriptor is stored with
    /// <see cref="MessageLane.Bus"/> because the direction requires a value, but the registry lookup
    /// ignores the lane for bus-scope receive descriptors, so it runs for bus and queue deliveries alike.
    /// </remarks>
    public MiddlewareRegistration AddReceiveMiddleware<T>()
        where T : class, IReceiveMiddleware
    {
        return _AddMiddleware<T>(
            MiddlewareDirection.Receive,
            MiddlewareScope.Bus,
            typeof(IReceiveMiddleware),
            typeof(ReceiveContext),
            messageType: null,
            lane: MessageLane.Bus
        );
    }

    /// <summary>Registers receive middleware that intercepts inbound deliveries for a specific payload type and lane.</summary>
    /// <typeparam name="TMiddleware">The middleware implementation type.</typeparam>
    /// <typeparam name="TMessage">The consumer payload type this middleware targets.</typeparam>
    /// <param name="lane">The message lane this middleware targets.</param>
    /// <returns>A <see cref="MiddlewareRegistration"/> handle for chaining priority configuration.</returns>
    public MiddlewareRegistration AddReceiveMiddlewareFor<TMiddleware, TMessage>(MessageLane lane)
        where TMiddleware : class, IReceiveMiddleware
        where TMessage : class
    {
        return _AddMiddleware<TMiddleware>(
            MiddlewareDirection.Receive,
            MiddlewareScope.Message,
            typeof(IReceiveMiddleware),
            typeof(ReceiveContext),
            typeof(TMessage),
            lane
        );
    }

    private MiddlewareRegistration _AddMiddleware<TMiddleware>(
        MiddlewareDirection direction,
        MiddlewareScope scope,
        Type serviceType,
        Type contextType,
        Type? messageType,
        MessageLane lane
    )
        where TMiddleware : class
    {
        Services.TryAddEnumerable(ServiceDescriptor.Scoped(serviceType, typeof(TMiddleware)));

        var descriptor = _GetOrAddRegistry()
            .AddOrGet(
                new MiddlewareDescriptorInput(
                    direction,
                    scope,
                    typeof(TMiddleware),
                    serviceType,
                    contextType,
                    messageType,
                    lane
                )
            );

        return new MiddlewareRegistration(this, descriptor);
    }

    private IMiddlewareDescriptorRegistry _GetOrAddRegistry()
    {
        return GetOrAddMiddlewareDescriptorRegistry(Services);
    }

    internal static IMiddlewareDescriptorRegistry GetOrAddMiddlewareDescriptorRegistry(IServiceCollection services)
    {
        Argument.IsNotNull(services);

        var registry = services
            .Where(static descriptor =>
                descriptor.ServiceType == typeof(IMiddlewareDescriptorRegistry)
                || descriptor.ServiceType == typeof(MiddlewareDescriptorRegistry)
            )
            .Select(static descriptor => descriptor.ImplementationInstance)
            .OfType<IMiddlewareDescriptorRegistry>()
            .FirstOrDefault();

        if (registry is not null)
        {
            return registry;
        }

        registry = new MiddlewareDescriptorRegistry();
        services.RemoveAll<MiddlewareDescriptorRegistry>();
        services.RemoveAll<IMiddlewareDescriptorRegistry>();
        services.AddSingleton((MiddlewareDescriptorRegistry)registry);
        services.AddSingleton(registry);

        return registry;
    }

    // Returns the closed middleware interface the type implements as its service type, so registration never closes a
    // generic type itself.
    private static (Type ServiceType, Type ContextType) _GetMiddlewareServiceType(
        Type middlewareType,
        Type openMiddlewareType,
        Type baseContextType
    )
    {
        var serviceTypes = middlewareType
            .GetInterfaces()
            .Where(type => type.IsGenericType && type.GetGenericTypeDefinition() == openMiddlewareType)
            .ToArray();

        if (serviceTypes.Length == 0)
        {
            throw new ArgumentException(
                $"Middleware `{middlewareType.FullName}` must implement `{openMiddlewareType.Name}`.",
                nameof(middlewareType)
            );
        }

        if (serviceTypes.Length > 1)
        {
            throw new ArgumentException(
                $"Middleware `{middlewareType.FullName}` must implement exactly one `{openMiddlewareType.Name}` interface.",
                nameof(middlewareType)
            );
        }

        var serviceType = serviceTypes[0];
        var contextType = serviceType.GetGenericArguments()[0];

        if (!baseContextType.IsAssignableFrom(contextType))
        {
            throw new ArgumentException(
                $"Middleware `{middlewareType.FullName}` context `{contextType.FullName}` must derive from `{baseContextType.FullName}`.",
                nameof(middlewareType)
            );
        }

        return (serviceType, contextType);
    }

    /// <summary>
    /// Registers an <see cref="IDistributedLock"/> instance for messaging's isolated lock scope
    /// and enables <see cref="MessagingOptions.UseStorageLock"/>.
    /// </summary>
    /// <param name="provider">The lock provider instance to use for distributed retry coordination.</param>
    /// <remarks>
    /// Messaging keeps its lock provider under an internal keyed-DI key so it never conflicts with
    /// any other <see cref="IDistributedLock"/> registered at the application level.
    /// Calling this method implicitly sets <c>UseStorageLock = true</c>.
    /// Last-wins: calling this method (or its factory overload) more than once replaces any prior
    /// messaging lock provider registration.
    /// </remarks>
    public MessagingBuilder UseDistributedLock(IDistributedLock provider)
    {
        Argument.IsNotNull(provider);

        _RemoveExistingMessagingLockProvider();
        Services.AddKeyedSingleton(MessagingKeys.LockProvider, provider);
        Services.Configure<MessagingOptions>(o => o.UseStorageLock = true);
        return this;
    }

    /// <summary>
    /// Registers a factory-resolved <see cref="IDistributedLock"/> for messaging's isolated lock scope
    /// and enables <see cref="MessagingOptions.UseStorageLock"/>.
    /// </summary>
    /// <param name="factory">A factory delegate that receives the <see cref="IServiceProvider"/> and returns the lock provider.</param>
    /// <remarks>
    /// Use this overload when the provider itself depends on other DI-registered services.
    /// Messaging keeps its lock provider under an internal keyed-DI key so it never conflicts with
    /// any other <see cref="IDistributedLock"/> registered at the application level.
    /// Calling this method implicitly sets <c>UseStorageLock = true</c>.
    /// Last-wins: calling this method (or its instance overload) more than once replaces any prior
    /// messaging lock provider registration.
    /// </remarks>
    public MessagingBuilder UseDistributedLock(Func<IServiceProvider, IDistributedLock> factory)
    {
        Argument.IsNotNull(factory);

        _RemoveExistingMessagingLockProvider();
        Services.AddKeyedSingleton<IDistributedLock>(MessagingKeys.LockProvider, (sp, _) => factory(sp));
        Services.Configure<MessagingOptions>(o => o.UseStorageLock = true);
        return this;
    }

    private void _RemoveExistingMessagingLockProvider()
    {
        for (var i = Services.Count - 1; i >= 0; i--)
        {
            var descriptor = Services[i];
            if (
                descriptor.ServiceType == typeof(IDistributedLock)
                && descriptor.IsKeyedService
                && Equals(descriptor.ServiceKey, MessagingKeys.LockProvider)
            )
            {
                Services.RemoveAt(i);
            }
        }
    }
}

/// <summary>
/// A marker service used internally to verify that the messaging service has been registered on a <see cref="IServiceCollection"/>.
/// This service is registered when <c>AddHeadlessMessaging()</c> is called during dependency injection setup.
/// </summary>
internal sealed class MessagingMarkerService
{
    /// <summary>
    /// Gets or sets the name identifier for the messaging service.
    /// </summary>
    public string Name { get; set; }

    /// <summary>
    /// Gets or sets the version of the messaging assembly.
    /// </summary>
    public string Version { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="MessagingMarkerService"/> class with the specified name.
    /// Automatically retrieves and stores the messaging assembly version information.
    /// </summary>
    /// <param name="name">The name identifier for the messaging service.</param>
    public MessagingMarkerService(string name)
    {
        Name = name;

        try
        {
            Version = FileVersionInfo.GetVersionInfo(Assembly.GetExecutingAssembly().Location).ProductVersion!;
        }
#pragma warning disable ERP022 // Version is diagnostic; any failure, such as an empty Location in single-file apps, falls back to N/A.
        catch
        {
            Version = "N/A"; // Fallback in case of any error retrieving version info
        }
#pragma warning restore ERP022
    }
}

/// <summary>
/// Names the message storage a storage provider registered, so the test harness and the dashboard can tell which one
/// it is.
/// </summary>
/// <remarks>
/// A storage provider adds exactly one instance, as a singleton, from its <see cref="IMessagesOptionsExtension"/>.
/// </remarks>
/// <param name="name">The storage's display name, such as <c>PostgreSql</c> or <c>SqlServer</c>.</param>
/// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
public sealed class MessageStorageMarkerService(string name)
{
    /// <summary>Gets the storage's display name.</summary>
    public string Name { get; } = Argument.IsNotNullOrWhiteSpace(name);
}

/// <summary>
/// Names the message transport a transport provider registered. The messaging test harness finds the transport by it to
/// swap in the in-memory one, and the dashboard shows the name.
/// </summary>
/// <remarks>
/// A transport provider adds exactly one instance, as a singleton built from the instance itself (not a factory), from
/// its <see cref="IMessagesOptionsExtension"/>, because the registration is inspected before the container is built.
/// </remarks>
/// <param name="name">The transport's display name, such as <c>RabbitMQ</c> or <c>Kafka</c>.</param>
/// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
/// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
public sealed class MessageQueueMarkerService(string name)
{
    /// <summary>Gets the transport provider's display name.</summary>
    public string Name { get; } = Argument.IsNotNullOrWhiteSpace(name);

    /// <summary>
    /// Gets the name of the named transport this provider serves, as passed to
    /// <see cref="MessagingSetupBuilder.AddTransport"/>, or <see langword="null"/> for the default transport.
    /// </summary>
    public string? TransportName { get; init; }
}

/// <summary>
/// A marker service registered when the host opts in to sending requests. Bootstrap reads it to reject a transport
/// without a reply channel before the host reports ready; a host without it opens no reply listener.
/// </summary>
internal sealed class RequestReplyMarkerService;
