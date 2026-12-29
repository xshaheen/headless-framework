// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Testing.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Messaging.Testing;

/// <summary>Extension methods for <see cref="MessagingTestHarness"/>.</summary>
public static class MessagingTestHarnessExtensions
{
    /// <summary>Registers the primary storage inspector without changing the transport or starting a harness.</summary>
    /// <exception cref="ArgumentNullException">The service collection is null.</exception>
    public static IServiceCollection AddMessagingStorageInspector(this IServiceCollection services)
    {
        Argument.IsNotNull(services);
        services.TryAddSingleton(sp => new MessagingStorageInspector(
            sp.GetRequiredService<IDataStorage>(),
            sp.GetRequiredService<IMessagePublishRequestFactory>()
        ));
        return services;
    }

    /// <summary>
    /// Intercepts outbox writes on the built-in stores. Throw from a callback to fail the call. The last registration wins.
    /// </summary>
    /// <remarks>
    /// Callbacks run synchronously and may run concurrently. A batch runs all before callbacks before writing and
    /// all after callbacks on success. An after callback runs before an enlisted transaction commits, but a standalone
    /// write is already durable. The caller owns rollback. In-memory enlistment records the write in the unit's buffer.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The service collection is null.</exception>
    /// <exception cref="ArgumentException">Neither callback is supplied.</exception>
    public static IServiceCollection AddMessagingStorageInterceptor(
        this IServiceCollection services,
        Action<OutboxStoreContext>? beforeStore = null,
        Action<OutboxStoreContext>? afterStore = null
    )
    {
        Argument.IsNotNull(services);
        Argument.IsTrue(beforeStore is not null || afterStore is not null, "Supply at least one store callback.");
        services.AddSingleton<IOutboxStoreInterceptor>(new OutboxStoreInterceptor(beforeStore, afterStore));
        return services;
    }

    /// <summary>
    /// Gets the singleton <see cref="TestConsumer{TMessage}"/> registered for <typeparamref name="TMessage"/>.
    /// </summary>
    /// <typeparam name="TMessage">The message type the consumer handles.</typeparam>
    /// <param name="harness">The messaging test harness.</param>
    /// <returns>The registered <see cref="TestConsumer{TMessage}"/> singleton instance.</returns>
    /// <remarks>
    /// To use this method, register the consumer as a singleton before calling
    /// <see cref="MessagingTestHarness.CreateAsync"/> — for example:
    /// <code>
    /// services.AddSingleton&lt;TestConsumer&lt;MyMessage&gt;&gt;();
    /// setup.Subscribe&lt;TestConsumer&lt;MyMessage&gt;&gt;("my-message-name");
    /// </code>
    /// </remarks>
    public static TestConsumer<TMessage> GetTestConsumer<TMessage>(this MessagingTestHarness harness)
        where TMessage : class
    {
        Argument.IsNotNull(harness);

        return harness.GetRequiredService<TestConsumer<TMessage>>();
    }

    /// <summary>
    /// Registers the messaging test harness recording infrastructure into an existing
    /// <see cref="IServiceCollection"/>. Use this when the application host owns the
    /// <see cref="IServiceProvider"/> lifecycle (e.g. <c>WebApplicationFactory</c>, <c>IHost</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call this <strong>after</strong> <c>AddHeadlessMessaging</c> so that the transport and
    /// pipeline registrations exist to be decorated. The host is responsible for bootstrapping
    /// and disposal — the harness resolved from DI will <strong>not</strong> dispose the container.
    /// </para>
    /// <para>
    /// The harness records over the in-memory transport only. When the application registers a broker transport, call
    /// <see cref="ReplaceMessagingTransportWithInMemory"/> first; otherwise this method throws rather than record over
    /// a broker the test may not reach. Any storage is accepted, so the test can keep the application's database.
    /// </para>
    /// <para>
    /// <strong>Example with WebApplicationFactory:</strong>
    /// <code>
    /// var factory = new WebApplicationFactory&lt;Program&gt;()
    ///     .WithWebHostBuilder(b =&gt; b.ConfigureTestServices(services =&gt;
    ///     {
    ///         services.ReplaceMessagingTransportWithInMemory().AddMessagingTestHarness();
    ///     }));
    ///
    /// var client = factory.CreateClient();
    /// var harness = factory.Services.GetRequiredService&lt;MessagingTestHarness&gt;();
    ///
    /// await client.PostAsJsonAsync("/orders", new { Id = "ORD-1" });
    /// await harness.WaitForConsumedAsync&lt;OrderCreated&gt;(TimeSpan.FromSeconds(5));
    /// </code>
    /// </para>
    /// </remarks>
    /// <param name="services">The service collection to decorate.</param>
    /// <returns>The same <paramref name="services"/> instance for chaining.</returns>
    /// <exception cref="InvalidOperationException">
    /// The host registers no transport or no storage, or its transport is not the in-memory one.
    /// </exception>
    public static IServiceCollection AddMessagingTestHarness(this IServiceCollection services)
    {
        Argument.IsNotNull(services);

        MessagingTestHarness.ConfigureServices(services);
        return services;
    }

    /// <summary>
    /// Registers a transport-agnostic <see cref="MessageStateObserver"/> into <paramref name="services"/> so tests
    /// running against any broker (RabbitMQ, Kafka, Redis, Amazon SQS, Azure Service Bus, NATS, or in-memory) and any
    /// storage can await post-commit outbox and inbox status transitions without replacing the transport or polling
    /// storage tables.
    /// </summary>
    /// <param name="services">The service collection to register into.</param>
    /// <returns>The same <paramref name="services"/> instance for chaining.</returns>
    public static IServiceCollection AddMessagingStateObserver(this IServiceCollection services)
    {
        Argument.IsNotNull(services);

        MessageStateObserver.ConfigureServices(services);
        return services;
    }

    /// <summary>
    /// Replaces the broker transport the application registered through <c>AddHeadlessMessaging</c>, such as RabbitMQ,
    /// Kafka, Amazon SQS, Azure Service Bus, NATS, or Redis, with the in-memory transport, so the application's
    /// own registration runs in a test without a broker.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it after <c>AddHeadlessMessaging</c> and before <see cref="AddMessagingTestHarness"/>; in a
    /// <c>WebApplicationFactory</c>, inside <c>ConfigureTestServices</c>, which runs after the application's
    /// registrations: <c>services.ReplaceMessagingTransportWithInMemory().AddMessagingTestHarness()</c>.
    /// </para>
    /// <para>
    /// It removes exactly what the transport's <c>setup.Use…()</c> call registered: its transports, consumer client
    /// factory, connection pools, capability declaration, options with their start-time validators, processing servers,
    /// and health checks. Then it registers what <c>setup.UseInMemory()</c> would. Storage, consumers, contracts, and
    /// everything else the application registered stay, so the test keeps the application's database. A host that
    /// already uses the in-memory transport is left unchanged, so calling it twice is harmless.
    /// </para>
    /// <para>
    /// The in-memory transport has no routing affinity. A host whose messages require it, through
    /// <c>RequireRoutingAffinity()</c>, fails at startup with a <see cref="MessagingConfigurationException"/> that names
    /// those messages and the replaced transport; test them against the real broker instead.
    /// </para>
    /// </remarks>
    /// <param name="services">The application's service collection.</param>
    /// <returns>The same <paramref name="services"/> instance for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// <c>AddHeadlessMessaging</c> has not run on <paramref name="services"/>, <see cref="AddMessagingTestHarness"/>
    /// already ran, or a transport was registered directly on the collection instead of through its <c>setup.Use…()</c>
    /// call.
    /// </exception>
    public static IServiceCollection ReplaceMessagingTransportWithInMemory(this IServiceCollection services)
    {
        Argument.IsNotNull(services);

        InMemoryTransportReplacement.Apply(services);
        return services;
    }

    /// <summary>
    /// Resets the <see cref="MessagingTestHarness"/> registered in <paramref name="services"/>, after its in-flight
    /// publish and consume work has settled (see
    /// <see cref="MessagingTestHarness.ResetAsync(MessagingHarnessResetOptions, CancellationToken)"/>). Does nothing
    /// when no harness is registered, so a shared test-state reset can call it for hosts with and without messaging.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it from a fixture's per-test reset against the host's root provider, for example
    /// <c>await server.Services.ResetMessagingHarnessAsync(cancellationToken)</c>.
    /// </para>
    /// <para>
    /// It waits on every in-flight row in the storage (<see cref="StorageWaitScope.All"/>). When several hosts share
    /// one database, use <see cref="ResetMessagingHarnessAsync(IServiceProvider, StorageWaitScope, CancellationToken)"/> with
    /// <see cref="StorageWaitScope.ThisHost"/> instead, so a row another host stored and abandoned does not hold it.
    /// </para>
    /// </remarks>
    /// <param name="services">The host's service provider.</param>
    /// <param name="cancellationToken">Cancels the wait for in-flight work.</param>
    /// <returns>A task that completes when the harness is reset, or immediately when none is registered.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="services"/> is <see langword="null"/>.</exception>
    /// <exception cref="TimeoutException">In-flight work did not settle within <see cref="MessagingTestHarness.DefaultTimeout"/>.</exception>
    public static Task ResetMessagingHarnessAsync(
        this IServiceProvider services,
        CancellationToken cancellationToken = default
    ) => services.ResetMessagingHarnessAsync(StorageWaitScope.All, cancellationToken);

    /// <summary>
    /// Resets the host's registered <see cref="MessagingTestHarness"/>, waiting for the stored rows selected by
    /// <paramref name="storageWait"/>. Completes immediately when the host has no harness.
    /// </summary>
    /// <param name="services">The host's service provider.</param>
    /// <param name="storageWait">Which stored rows to wait for. Use <see cref="StorageWaitScope.ThisHost"/> when hosts share storage.</param>
    /// <param name="cancellationToken">Cancels the wait for in-flight work.</param>
    /// <returns>A task that completes when the harness is reset, or immediately when none is registered.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.ComponentModel.InvalidEnumArgumentException">A harness is registered and <paramref name="storageWait"/> is undefined.</exception>
    /// <exception cref="TimeoutException">In-flight work did not settle within <see cref="MessagingTestHarness.DefaultTimeout"/>.</exception>
    // Keep a positional default argument bound to the cancellation-token overload.
    [OverloadResolutionPriority(-1)]
    public static Task ResetMessagingHarnessAsync(
        this IServiceProvider services,
        StorageWaitScope storageWait,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(services);

        var harness = services.GetService<MessagingTestHarness>();

        return harness?.ResetAsync(new MessagingHarnessResetOptions { StorageWait = storageWait }, cancellationToken)
            ?? Task.CompletedTask;
    }
}
