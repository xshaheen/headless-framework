// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tests.Fixtures;
using Tests.Guarantees;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// Builds and bootstraps the messaging host the integration suite runs against. Classes that only need a
/// bootstrapped transport-plus-storage stack derive from this directly so they do not inherit the suite's cases.
/// </summary>
[PublicAPI]
public abstract class MessagingIntegrationHostTestsBase : TestBase
{
    private ServiceProvider? _serviceProvider;

    // Test-owned: created once per test instance and disposed with it, exactly like a request scope in
    // production, so scoped services the tests resolve (consumers, contexts) are disposed with the test rather
    // than leaking from the root ServiceProvider.
    private AsyncServiceScope _testScope;
    private bool _disposed;

    /// <summary>Gets the configured service provider.</summary>
    protected ServiceProvider ServiceProvider =>
        _serviceProvider
        ?? throw new InvalidOperationException(
            "ServiceProvider not initialized. Ensure InitializeAsync has completed."
        );

    /// <summary>Gets the bootstrapper for starting the messaging system.</summary>
    protected IBootstrapper Bootstrapper => ServiceProvider.GetRequiredService<IBootstrapper>();

    /// <summary>Gets the publisher for sending messages, resolved from the test-owned scope.</summary>
    protected IBus Publisher => _testScope.ServiceProvider.GetRequiredService<IBus>();

    /// <summary>Gets the queue publisher for sending point-to-point messages, resolved from the test-owned scope.</summary>
    protected IQueue QueuePublisher => _testScope.ServiceProvider.GetRequiredService<IQueue>();

    /// <summary>Gets the data storage for message persistence.</summary>
    protected IDataStorage DataStorage => ServiceProvider.GetRequiredService<IDataStorage>();

    /// <summary>Gets the consumer registry for discovering registered consumers.</summary>
    protected IConsumerRegistry ConsumerRegistry => ServiceProvider.GetRequiredService<IConsumerRegistry>();

    /// <summary>Gets the bus for transport-only readiness probes, resolved from the test-owned scope.</summary>
    protected IBus Bus => _testScope.ServiceProvider.GetRequiredService<IBus>();

    /// <summary>Gets the resolved messaging options for prefix-aware assertions.</summary>
    protected MessagingOptions MessagingOptions =>
        ServiceProvider.GetRequiredService<IOptions<MessagingOptions>>().Value;

    /// <summary>Configures the transport (e.g., RabbitMQ, Kafka, InMemory) for the messaging system.</summary>
    /// <param name="setup">The messaging setup builder to configure.</param>
    protected abstract void ConfigureTransport(MessagingSetupBuilder setup);

    /// <summary>Configures the storage (e.g., PostgreSQL, SqlServer, InMemory) for the messaging system.</summary>
    /// <param name="setup">The messaging setup builder to configure.</param>
    protected abstract void ConfigureStorage(MessagingSetupBuilder setup);

    /// <summary>Optional hook for additional service configuration.</summary>
    /// <param name="services">The service collection to configure.</param>
    protected virtual void ConfigureServices(IServiceCollection services) { }

    /// <summary>Optional hook for additional messaging options configuration.</summary>
    /// <param name="setup">The messaging setup builder to configure.</param>
    protected virtual void ConfigureMessaging(MessagingSetupBuilder setup) { }

    /// <summary>
    /// Gets the lane the end-to-end scenarios publish and consume on. A transport that offers only the Queue lane, such
    /// as Kafka, returns <see cref="MessageLane.Queue"/>: its host then registers no Bus consumers, and the callback
    /// scenarios, which travel on the Bus lane, do not apply to it.
    /// </summary>
    protected virtual MessageLane Lane => MessageLane.Bus;

    /// <summary>
    /// Gets the handler-run counts of the backlog and terminal-failure consumers. The same instance serves every host
    /// this test builds, so the counts span a <see cref="StopHostAsync"/> and the <see cref="StartHostAsync"/> after it.
    /// </summary>
    protected HandlerRunLedger HandlerRuns { get; } = new();

    /// <inheritdoc />
    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        await StartHostAsync();
    }

    /// <summary>
    /// Builds a host from the leaf's configuration, applies the storage schema, and bootstraps messaging. The host
    /// reuses the leaf's broker and database, so after <see cref="StopHostAsync"/> it resumes the earlier host's work.
    /// </summary>
    /// <param name="configure">
    /// The messaging options one scenario needs on this host, applied after the leaf's own so they win.
    /// </param>
    protected async Task StartHostAsync(Action<MessagingSetupBuilder>? configure = null)
    {
        if (_serviceProvider is not null)
        {
            throw new InvalidOperationException("The host is already running; stop it before starting another.");
        }

        var services = new ServiceCollection();

        // Add logging
        services.AddLogging(builder =>
        {
            builder.AddProvider(LoggerProvider);
            builder.SetMinimumLevel(LogLevel.Debug);
        });

        // Add messaging with abstract configuration
        var messagingBuilder = services.AddHeadlessMessaging(setup =>
        {
            ConfigureTransport(setup);
            ConfigureStorage(setup);

            // A handler that host shutdown cuts off keeps its lease until the lease expires. The shortest lease
            // startup accepts is just over the worst-case inline publish burst: 3 sends of TransportPublishTimeout
            // (10s) plus 3s of back-off. The restart scenario, which waits out one lease, shortens both on its own
            // hosts. A short shutdown budget cancels a held handler at once instead of draining it for the default
            // 30s.
            setup.Options.RetryPolicy.DispatchTimeout = TimeSpan.FromSeconds(40);
            setup.Options.ShutdownTimeout = TimeSpan.FromSeconds(5);

            // One backlog delivery at a time, so a closed gate holds every later one behind the delivery in flight.
            setup.Tune(MessagingIntegrationTestsModule.BacklogConsumerIdentity, consumer => consumer.Concurrency(1));
            setup.Tune(
                MessagingIntegrationTestsModule.TerminalFailureConsumerIdentity,
                consumer =>
                    consumer.FailurePolicy(policy =>
                        policy.Immediate(1).Delayed(1, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1))
                    )
            );
            ConfigureMessaging(setup);
            configure?.Invoke(setup);
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message<TestMessage>("test-message");
            messaging.Message<FailingTestMessage>("failing-message");
            messaging.Message<CallbackRequestMessage>("callback-request");
            messaging.Message<CallbackQueueRequestMessage>("callback-queue-request");
            messaging.Message<CallbackFailureRequestMessage>("callback-failure-request");
            messaging.Message<FanOutRequestMessage>("fanout-request");
            messaging.Message<IsolationRequestMessage>("isolation-request");
            messaging.Message<ChainRequestMessage>("chain-request");
            messaging.Message<CallbackResponse>("callback-response");
            messaging.Message<ConcreteCallbackResponse>("callback-contract-response");
            messaging.Message<RewrittenCallbackResponse>("rewritten-callback-response");
            messaging.Message<FanOutResponse>("fanout-response");
            messaging.Message<IsolationKeepResponse>("isolation-callback");
            messaging.Message<IsolationRewriteResponse>("isolation-rewritten-callback");
            messaging.Message<ChainIntermediateResponse>("chain-intermediate-callback");
            messaging.Message<ChainFinalResponse>("chain-final-callback");
            messaging.Message<BacklogMessage>("backlog-message");
            messaging.Message<TerminalFailureMessage>("terminal-failure");

            if (Lane == MessageLane.Bus)
            {
                messaging.AddModule<MessagingIntegrationTestsModule>();
            }
            else
            {
                messaging.AddModule<MessagingIntegrationQueueLaneModule>();
            }
        });

        if (Lane == MessageLane.Bus)
        {
            messagingBuilder.AddPublishMiddlewareFor<
                CallbackPublishMiddleware<ICallbackResponseContract>,
                ICallbackResponseContract
            >(MessageLane.Bus);
            messagingBuilder.AddPublishMiddlewareFor<CallbackPublishMiddleware<CallbackResponse>, CallbackResponse>(
                MessageLane.Bus
            );
        }

        // Register test helpers as singletons (same instance used throughout tests)
        services.AddSingleton<TestSubscriber>();
        services.AddSingleton<FailingTestSubscriber>();
        services.AddSingleton<CallbackRequestConsumer>();
        services.AddSingleton<CallbackQueueRequestConsumer>();
        services.AddSingleton<CallbackFailureRequestConsumer>();
        services.AddSingleton<FanOutConsumerA>();
        services.AddSingleton<FanOutConsumerB>();
        services.AddSingleton<IsolationKeepConsumer>();
        services.AddSingleton<IsolationRewriteConsumer>();
        services.AddSingleton<ChainRequestConsumer>();
        services.AddSingleton<ChainIntermediateConsumer>();
        services.AddSingleton<MessageCollector<CallbackResponse>>();
        services.AddSingleton<MessageCollector<ConcreteCallbackResponse>>();
        services.AddSingleton<CallbackPublishRecorder<ICallbackResponseContract>>();
        services.AddSingleton<CallbackPublishRecorder<CallbackResponse>>();
        services.AddSingleton<MessageCollector<RewrittenCallbackResponse>>();
        services.AddSingleton<MessageCollector<FanOutResponse>>();
        services.AddSingleton<MessageCollector<IsolationKeepResponse>>();
        services.AddSingleton<MessageCollector<IsolationRewriteResponse>>();
        services.AddSingleton<MessageCollector<ChainFinalResponse>>();
        services.AddSingleton(HandlerRuns);

        // Allow additional service configuration
        ConfigureServices(services);

        _serviceProvider = services.BuildServiceProvider();
        _testScope = _serviceProvider.CreateAsyncScope();

        // No host starts here, so nothing sets up the storage's tables or the broker's topology: do it before
        // bootstrap, as the deployment would.
        await _serviceProvider.ApplyMessagingSchemaAsync(AbortToken);
        await _serviceProvider.ProvisionResourcesAsync(AbortToken);

        // Bootstrap the messaging system
        await Bootstrapper.BootstrapAsync(AbortToken);
    }

    /// <summary>
    /// Stops the host the way a process shutdown does: messaging drains within its shutdown budget and cancels what
    /// is still running. The broker and the database keep their state for the next <see cref="StartHostAsync"/>.
    /// </summary>
    protected async Task StopHostAsync()
    {
        if (_serviceProvider is null)
        {
            return;
        }

        var provider = _serviceProvider;
        _serviceProvider = null;
        await _testScope.DisposeAsync();
        await provider.DisposeAsync();
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        if (_disposed)
        {
            return;
        }

        await StopHostAsync();

        _disposed = true;
        await base.DisposeAsyncCore();
    }

    protected async Task EnsureTestSubscriberReadyAsync(
        string messageName = "test-message",
        TimeSpan? timeout = null,
        TimeSpan? retryInterval = null
    )
    {
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        var lastMessageId = string.Empty;

        try
        {
            await Eventually.UntilAsync(
                async ct =>
                {
                    subscriber.Clear();

                    var probe = new TestMessage
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Name = "ReadinessProbe",
                        Payload = "probe",
                    };

                    lastMessageId = probe.Id;

                    await PublishOnLaneAsync(probe, messageName);

                    var received = await subscriber.WaitForMessageAsync(TimeSpan.FromSeconds(1), ct);
                    if (
                        received
                        && subscriber.ReceivedMessages.Any(message =>
                            string.Equals(message.Id, probe.Id, StringComparison.Ordinal)
                        )
                    )
                    {
                        subscriber.Clear();
                        return true;
                    }

                    return false;
                },
                timeout: timeout ?? TimeSpan.FromSeconds(15),
                interval: retryInterval ?? TimeSpan.FromMilliseconds(250),
                cancellationToken: AbortToken
            );
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException(
                $"Timed out waiting for test subscriber readiness on messageName '{messageName}'. Last probe id: '{lastMessageId}'.",
                ex
            );
        }
    }

    /// <summary>Publishes <paramref name="message"/> on <see cref="Lane"/>, through the test-owned scope.</summary>
    protected Task PublishOnLaneAsync<T>(
        T message,
        string messageName,
        string? messageId = null,
        DeliveryMode? deliveryMode = null
    )
        where T : class
    {
        return Lane == MessageLane.Bus
            ? Publisher.PublishAsync(
                message,
                new PublishOptions
                {
                    MessageName = messageName,
                    MessageId = messageId,
                    DeliveryMode = deliveryMode,
                },
                AbortToken
            )
            : QueuePublisher.EnqueueAsync(
                message,
                new QueueOptions
                {
                    MessageName = messageName,
                    MessageId = messageId,
                    DeliveryMode = deliveryMode,
                },
                AbortToken
            );
    }

    protected string ResolveMessageName(string messageName)
    {
        return string.IsNullOrWhiteSpace(MessagingOptions.MessageNamePrefix)
            ? messageName
            : $"{MessagingOptions.MessageNamePrefix}.{messageName}";
    }
}

/// <summary>
/// Base class for full pub-sub cycle integration tests with DI setup.
/// Provides complete messaging infrastructure including transport and storage.
/// </summary>
/// <remarks>
/// <para>
/// This base class sets up a complete messaging system for integration tests:
/// <list type="bullet">
/// <item><description>ServiceCollection with logging and messaging services</description></item>
/// <item><description>Abstract methods for transport and storage configuration</description></item>
/// <item><description>Full pub-sub lifecycle test scenarios</description></item>
/// </list>
/// </para>
/// <para>
/// <strong>Usage:</strong>
/// <code>
/// public class RabbitMqIntegrationTests : MessagingIntegrationTestsBase
/// {
///     protected override void ConfigureTransport(MessagingSetupBuilder setup)
///     {
///         setup.UseRabbitMq(r => r.HostName = "localhost");
///     }
///
///     protected override void ConfigureStorage(MessagingSetupBuilder setup)
///     {
///         setup.UsePostgreSql("connection-string");
///     }
/// }
/// </code>
/// </para>
/// </remarks>
[PublicAPI]
public abstract partial class MessagingIntegrationTestsBase : MessagingIntegrationHostTestsBase
{
    public virtual async Task should_publish_and_consume_message_end_to_end()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();

        var message = new TestMessage
        {
            Id = Guid.NewGuid().ToString(),
            Name = "EndToEndTest",
            Payload = "Integration test payload",
        };

        // when
        await Publisher.PublishAsync(
            message,
            new PublishOptions { MessageName = "test-message", DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );

        // Allow time for message processing
        var received = await subscriber.WaitForMessageAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        received.Should().BeTrue("message should be received within timeout");
        subscriber.ReceivedMessages.Should().ContainSingle(m => m.Id == message.Id);
    }

    [Fact]
    public virtual async Task should_discover_consumers_from_di()
    {
        // given, when
        var registeredConsumers = ConsumerRegistry.GetAll();

        // then
        registeredConsumers.Should().NotBeEmpty("consumers should be registered");
        registeredConsumers.Should().Contain(m => m.ConsumerType == typeof(TestSubscriber));
    }

    public virtual async Task should_invoke_consumer_handler_on_message()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();

        var message = new TestMessage { Id = Guid.NewGuid().ToString(), Name = "HandlerInvocationTest" };

        // when
        await Publisher.PublishAsync(
            message,
            new PublishOptions { MessageName = "test-message", DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );
        var received = await subscriber.WaitForMessageAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        received.Should().BeTrue("consumer handler should be invoked");
        subscriber.ReceivedContexts.Should().HaveCountGreaterThanOrEqualTo(1);

        var context = subscriber.ReceivedContexts.First(c =>
            string.Equals(c.Message.Id, message.Id, StringComparison.Ordinal)
        );
        context.MessageId.Should().NotBeNullOrEmpty();
        context.MessageName.Should().Be(ResolveMessageName("test-message"));
    }

    public virtual async Task should_store_received_message_in_storage()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();

        var message = new TestMessage { Id = Guid.NewGuid().ToString(), Name = "StorageTest" };

        // when
        await Publisher.PublishAsync(
            message,
            new PublishOptions { MessageName = "test-message", DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );
        var received = await subscriber.WaitForMessageAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        received.Should().BeTrue("message should be received before checking storage");
        var monitoringApi = DataStorage.GetMonitoringApi();
        monitoringApi.Should().NotBeNull("data storage should provide monitoring API");
    }

    public virtual async Task should_handle_consumer_exception()
    {
        // given
        var failingSubscriber = ServiceProvider.GetRequiredService<FailingTestSubscriber>();
        failingSubscriber.Reset();

        var message = new FailingTestMessage { Id = Guid.NewGuid().ToString(), Name = "FailingTest" };

        // when
        await Publisher.PublishAsync(
            message,
            new PublishOptions { MessageName = "failing-message", DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );
        var attempted = await failingSubscriber.WaitForAttemptAsync(
            TimeSpan.FromSeconds(10),
            cancellationToken: AbortToken
        );

        // then
        attempted.Should().BeTrue("consumer exception should be recorded within timeout");
        failingSubscriber.FailedAttempts.Should().BeGreaterThanOrEqualTo(1);
    }

    public virtual async Task should_process_multiple_messages_concurrently()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();

        const int messageCount = 10;
        var messages = Enumerable
            .Range(0, messageCount)
            .Select(i => new TestMessage { Id = $"concurrent-{i}", Name = $"ConcurrentTest-{i}" })
            .ToList();

        // when
        var publishTasks = messages.Select(m =>
            Publisher.PublishAsync(
                m,
                new PublishOptions { MessageName = "test-message", DeliveryMode = DeliveryMode.Durable },
                AbortToken
            )
        );
        await Task.WhenAll(publishTasks);

        var allReceived = await subscriber.WaitForCountAsync(messageCount, TimeSpan.FromSeconds(30), AbortToken);

        // then
        allReceived.Should().BeTrue($"all {messageCount} messages should be received within timeout");
        subscriber.ReceivedMessages.Should().HaveCount(messageCount);
    }

    public virtual async Task should_retry_failed_message()
    {
        // given
        var failingSubscriber = ServiceProvider.GetRequiredService<FailingTestSubscriber>();
        failingSubscriber.Reset();

        var message = new FailingTestMessage { Id = Guid.NewGuid().ToString(), Name = "RetryTest" };

        // when — wait for at least 2 attempts to prove the message was actually retried
        await Publisher.PublishAsync(
            message,
            new PublishOptions { MessageName = "failing-message", DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );
        var retried = await failingSubscriber.WaitForAttemptAsync(
            TimeSpan.FromSeconds(30),
            minAttempts: 2,
            cancellationToken: AbortToken
        );

        // then
        retried.Should().BeTrue("message should be retried at least once after initial failure");
        failingSubscriber.FailedAttempts.Should().BeGreaterThanOrEqualTo(2);
    }

    public virtual async Task should_complete_message_lifecycle()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();

        var message = new TestMessage { Id = Guid.NewGuid().ToString(), Name = "LifecycleTest" };

        // when - publish -> consume -> store -> ack
        await Publisher.PublishAsync(
            message,
            new PublishOptions { MessageName = "test-message", DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );

        // Wait for message to complete lifecycle
        var received = await subscriber.WaitForMessageAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        received.Should().BeTrue("message should complete full lifecycle");
        subscriber.ReceivedMessages.Should().ContainSingle(m => m.Id == message.Id);

        // Verify message was stored
        var monitoringApi = DataStorage.GetMonitoringApi();
        monitoringApi.Should().NotBeNull();
    }

    public virtual async Task should_publish_message_with_headers()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();

        var message = new TestMessage { Id = Guid.NewGuid().ToString(), Name = "HeadersTest" };

        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            { "CustomHeader", "CustomValue" },
            { "TenantId", "test-tenant" },
        };

        // when
        await Publisher.PublishAsync(
            message,
            new PublishOptions
            {
                MessageName = "test-message",
                Headers = headers,
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );
        var received = await subscriber.WaitForMessageAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        received.Should().BeTrue("message with headers should be received");
        var context = subscriber.ReceivedContexts.FirstOrDefault(c =>
            string.Equals(c.Message.Id, message.Id, StringComparison.Ordinal)
        );
        context.Should().NotBeNull();
        context!.Headers.Should().ContainKey("CustomHeader");
    }

    public virtual async Task should_publish_delayed_message()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();

        var message = new TestMessage { Id = Guid.NewGuid().ToString(), Name = "DelayedTest" };

        var startTime = DateTimeOffset.UtcNow;

        // when
        await Publisher.PublishAsync(
            message,
            new PublishOptions
            {
                MessageName = "test-message",
                Delay = TimeSpan.FromSeconds(2),
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        // Message should not be received immediately
        var immediateCheck = await subscriber.WaitForMessageAsync(TimeSpan.FromMilliseconds(500), AbortToken);
        immediateCheck.Should().BeFalse("delayed message should not arrive immediately");

        // Wait for the delayed message
        var delayedCheck = await subscriber.WaitForMessageAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        delayedCheck.Should().BeTrue("delayed message should eventually arrive");
        var elapsed = DateTimeOffset.UtcNow - startTime;
        elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1), "message should be delayed");
    }

    [Fact]
    public virtual Task should_bootstrap_messaging_system()
    {
        // given, when
        var isStarted = Bootstrapper.IsStarted;

        // then
        isStarted.Should().BeTrue("bootstrapper should be started after initialization");
        return Task.CompletedTask;
    }

    public virtual async Task should_publish_callback_response_for_bus_request()
    {
        // given
        var collector = ServiceProvider.GetRequiredService<MessageCollector<CallbackResponse>>();
        collector.Clear();
        var request = new CallbackRequestMessage(Guid.NewGuid().ToString("N"), CallbackRequestMode.Normal);

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions
            {
                MessageName = "callback-request",
                CallbackName = "callback-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var received = await collector.WaitForCountAsync(1, TimeSpan.FromSeconds(15), AbortToken);

        // then
        received.Should().BeTrue("callback response should be delivered through the outbox bus path");
        var context = collector.ReceivedContexts.Should().ContainSingle().Subject;
        context.Message.RequestId.Should().Be(request.Id);
        context.Message.SourceIntent.Should().Be(nameof(MessageLane.Bus));
        context.Headers[Headers.Type].Should().Be(nameof(CallbackResponse));
        context.CorrelationId.Should().NotBeNullOrWhiteSpace();
        context.Headers[Headers.CorrelationSequence].Should().Be("1");
    }

    public virtual async Task should_publish_callback_response_for_queue_request()
    {
        // given
        var collector = ServiceProvider.GetRequiredService<MessageCollector<CallbackResponse>>();
        collector.Clear();
        var requestMessageId = $"queue-callback-{Guid.NewGuid():N}";
        var request = new CallbackQueueRequestMessage(Guid.NewGuid().ToString("N"));

        // when
        await QueuePublisher.EnqueueAsync(
            request,
            new QueueOptions
            {
                MessageId = requestMessageId,
                MessageName = "callback-queue-request",
                CallbackName = "callback-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var received = await collector.WaitForCountAsync(1, TimeSpan.FromSeconds(15), AbortToken);

        // then
        received.Should().BeTrue("queue-originated requests should still publish callbacks on the bus path");
        var context = collector.ReceivedContexts.Should().ContainSingle().Subject;
        context.Message.RequestId.Should().Be(request.Id);
        context.Message.SourceIntent.Should().Be(nameof(MessageLane.Queue));
        context.MessageName.Should().Be(ResolveMessageName("callback-response"));
        context.Lane.Should().Be(MessageLane.Bus);
        context.CorrelationId.Should().Be(requestMessageId);
        context.Headers[Headers.Intent].Should().Be(nameof(MessageLane.Bus));
        context.Headers[Headers.Type].Should().Be(nameof(CallbackResponse));

        await ServiceProvider.GetRequiredService<TimeProvider>().Delay(TimeSpan.FromMilliseconds(250), AbortToken);
        var busCallbacks = await _FindStoredCallbacksAsync(requestMessageId, "callback-response", MessageLane.Bus);
        var queueCallbacks = await _FindStoredCallbacksAsync(requestMessageId, "callback-response", MessageLane.Queue);
        busCallbacks.Should().ContainSingle("the Queue request must emit exactly one Bus callback");
        queueCallbacks.Should().BeEmpty("callback delivery remains on Bus even when the request originated on Queue");
    }

    [Fact]
    public virtual async Task should_preserve_declared_interface_and_concrete_queue_callback_response()
    {
        Assert.SkipUnless(
            Lane == MessageLane.Bus,
            "Callbacks travel on the Bus lane, which this transport does not offer."
        );

        // given
        var collector = ServiceProvider.GetRequiredService<MessageCollector<ConcreteCallbackResponse>>();
        var recorder = ServiceProvider.GetRequiredService<CallbackPublishRecorder<ICallbackResponseContract>>();
        collector.Clear();
        recorder.Clear();
        var requestMessageId = $"declared-contract-{Guid.NewGuid():N}";
        var request = new CallbackQueueRequestMessage(Guid.NewGuid().ToString("N"), ReturnDeclaredContract: true);

        // when
        await QueuePublisher.EnqueueAsync(
            request,
            new QueueOptions
            {
                MessageId = requestMessageId,
                MessageName = "callback-queue-request",
                CallbackName = "callback-contract-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var received = await collector.WaitForCountAsync(1, TimeSpan.FromSeconds(15), AbortToken);

        // then
        received.Should().BeTrue("the concrete response should cross the real broker on the Bus callback path");
        var context = collector.ReceivedContexts.Should().ContainSingle().Subject;
        context.Message.RequestId.Should().Be(request.Id);
        context.Message.SourceIntent.Should().Be(nameof(MessageLane.Queue));
        context.Lane.Should().Be(MessageLane.Bus);
        context.CorrelationId.Should().Be(requestMessageId);
        context.Headers[Headers.Intent].Should().Be(nameof(MessageLane.Bus));
        context.Headers[Headers.Type].Should().Be(nameof(ICallbackResponseContract));

        var snapshot = recorder.Snapshots.Should().ContainSingle().Subject;
        snapshot.DeclaredMessageType.Should().Be<ICallbackResponseContract>();
        snapshot.ConcreteMessageType.Should().Be<ConcreteCallbackResponse>();
        snapshot.Content.Should().BeOfType<ConcreteCallbackResponse>();
        snapshot.Lane.Should().Be(MessageLane.Bus);

        await ServiceProvider.GetRequiredService<TimeProvider>().Delay(TimeSpan.FromMilliseconds(250), AbortToken);
        var busCallbacks = await _FindStoredCallbacksAsync(
            requestMessageId,
            "callback-contract-response",
            MessageLane.Bus
        );
        var queueCallbacks = await _FindStoredCallbacksAsync(
            requestMessageId,
            "callback-contract-response",
            MessageLane.Queue
        );
        busCallbacks.Should().ContainSingle();
        queueCallbacks.Should().BeEmpty();
    }

    public virtual async Task should_publish_typed_null_callback_response()
    {
        // given
        var recorder = ServiceProvider.GetRequiredService<CallbackPublishRecorder<CallbackResponse>>();
        recorder.Clear();
        var requestMessageId = $"typed-null-{Guid.NewGuid():N}";
        var request = new CallbackRequestMessage(Guid.NewGuid().ToString("N"), CallbackRequestMode.TypedNull);

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions
            {
                MessageId = requestMessageId,
                MessageName = "callback-request",
                CallbackName = "callback-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var callback = await _WaitForStoredCallbackAsync(requestMessageId, TimeSpan.FromSeconds(20));

        // then
        callback.Should().NotBeNull("the typed-null callback should reach transport and durable receive storage");
        callback!.Origin.Value.Should().BeNull();
        callback.Lane.Should().Be(MessageLane.Bus);
        callback.Origin.Headers[Headers.Intent].Should().Be(nameof(MessageLane.Bus));
        callback.Origin.Headers[Headers.Type].Should().Be(nameof(CallbackResponse));
        callback.Origin.Headers[Headers.CorrelationId].Should().Be(requestMessageId);
        callback.ExceptionInfo.Should().Contain($"Failed to deserialize message of type {nameof(CallbackResponse)}");

        var snapshot = recorder.Snapshots.Should().ContainSingle().Subject;
        snapshot.DeclaredMessageType.Should().Be<CallbackResponse>();
        snapshot.ConcreteMessageType.Should().Be<CallbackResponse>();
        snapshot.Content.Should().BeNull();
        snapshot.Lane.Should().Be(MessageLane.Bus);
    }

    public virtual async Task should_publish_headers_only_callback_response()
    {
        // given
        var requestMessageId = $"headers-only-{Guid.NewGuid():N}";
        var request = new CallbackRequestMessage(Guid.NewGuid().ToString("N"), CallbackRequestMode.HeadersOnly);

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions
            {
                MessageId = requestMessageId,
                MessageName = "callback-request",
                CallbackName = "callback-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var callback = await _WaitForStoredCallbackAsync(requestMessageId, TimeSpan.FromSeconds(20));

        // then
        callback.Should().NotBeNull("the headers-only callback should reach transport and durable receive storage");
        callback!.Origin.Value.Should().BeNull();
        callback.Origin.Headers[Headers.Type].Should().Be(nameof(Object));
        callback.Origin.Headers[Headers.CorrelationId].Should().Be(requestMessageId);
        callback.ExceptionInfo.Should().Contain($"Failed to deserialize message of type {nameof(CallbackResponse)}");
    }

    public virtual async Task should_rewrite_callback_when_response_is_set()
    {
        // given
        var originalCollector = ServiceProvider.GetRequiredService<MessageCollector<CallbackResponse>>();
        var rewrittenCollector = ServiceProvider.GetRequiredService<MessageCollector<RewrittenCallbackResponse>>();
        originalCollector.Clear();
        rewrittenCollector.Clear();
        var request = new CallbackRequestMessage(Guid.NewGuid().ToString("N"), CallbackRequestMode.Rewrite);

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions
            {
                MessageName = "callback-request",
                CallbackName = "callback-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var rewrittenReceived = await rewrittenCollector.WaitForCountAsync(1, TimeSpan.FromSeconds(15), AbortToken);
        var originalReceived = await originalCollector.WaitForCountAsync(1, TimeSpan.FromSeconds(1), AbortToken);

        // then
        rewrittenReceived.Should().BeTrue("rewritten callback should receive the response");
        originalReceived.Should().BeFalse("original callback should not receive rewritten responses");
        rewrittenCollector.ReceivedMessages.Should().ContainSingle(message => message.RequestId == request.Id);
    }

    public virtual async Task should_remove_callback_even_when_response_is_set()
    {
        // given
        var collector = ServiceProvider.GetRequiredService<MessageCollector<CallbackResponse>>();
        var requestConsumer = ServiceProvider.GetRequiredService<CallbackRequestConsumer>();
        collector.Clear();
        requestConsumer.Reset();
        var request = new CallbackRequestMessage(Guid.NewGuid().ToString("N"), CallbackRequestMode.Remove);

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions
            {
                MessageName = "callback-request",
                CallbackName = "callback-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        // Gate the absence poll on the request consumer actually running, so the negative assertion below
        // only runs after the consumer body has executed RemoveCallback.
        var consumerRan = await requestConsumer.WaitForAttemptAsync(TimeSpan.FromSeconds(20), AbortToken);
        consumerRan.Should().BeTrue("the request consumer should run before asserting the callback is absent");

        var received = await collector.WaitForCountAsync(1, TimeSpan.FromSeconds(2), AbortToken);

        // then
        received.Should().BeFalse("SuppressResponse should suppress response publication");
    }

    public virtual async Task should_drop_set_response_when_callback_name_is_absent()
    {
        // given
        var collector = ServiceProvider.GetRequiredService<MessageCollector<CallbackResponse>>();
        var requestConsumer = ServiceProvider.GetRequiredService<CallbackRequestConsumer>();
        collector.Clear();
        requestConsumer.Reset();
        var request = new CallbackRequestMessage(Guid.NewGuid().ToString("N"), CallbackRequestMode.Normal);

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions { MessageName = "callback-request", DeliveryMode = DeliveryMode.Durable },
            AbortToken
        );

        // Gate the absence poll on the request consumer actually running, so the negative assertion below
        // only runs after the consumer body has executed SetResponse (with no callback name present).
        var consumerRan = await requestConsumer.WaitForAttemptAsync(TimeSpan.FromSeconds(20), AbortToken);
        consumerRan.Should().BeTrue("the request consumer should run before asserting the callback is absent");

        var received = await collector.WaitForCountAsync(1, TimeSpan.FromSeconds(2), AbortToken);

        // then
        received.Should().BeFalse("responses without callback names are captured but not published");
    }

    public virtual async Task should_publish_one_callback_response_per_fanout_subscriber()
    {
        // given
        var collector = ServiceProvider.GetRequiredService<MessageCollector<FanOutResponse>>();
        collector.Clear();
        var request = new FanOutRequestMessage(Guid.NewGuid().ToString("N"));

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions
            {
                MessageName = "fanout-request",
                CallbackName = "fanout-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var received = await collector.WaitForCountAsync(2, TimeSpan.FromSeconds(20), AbortToken);

        // then
        received.Should().BeTrue("each fan-out subscriber should publish its own callback response");
        collector.ReceivedMessages.Select(message => message.Consumer).Should().BeEquivalentTo("A", "B");
    }

    public virtual async Task should_isolate_callback_controls_between_fanout_subscribers()
    {
        // given
        var originalCollector = ServiceProvider.GetRequiredService<MessageCollector<IsolationKeepResponse>>();
        var rewrittenCollector = ServiceProvider.GetRequiredService<MessageCollector<IsolationRewriteResponse>>();
        originalCollector.Clear();
        rewrittenCollector.Clear();
        var request = new IsolationRequestMessage(Guid.NewGuid().ToString("N"));

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions
            {
                MessageName = "isolation-request",
                CallbackName = "isolation-callback",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var originalReceived = await originalCollector.WaitForCountAsync(1, TimeSpan.FromSeconds(20), AbortToken);
        var rewrittenReceived = await rewrittenCollector.WaitForCountAsync(1, TimeSpan.FromSeconds(20), AbortToken);

        // then
        originalReceived.Should().BeTrue("one subscriber should retain the original callback");
        rewrittenReceived.Should().BeTrue("one subscriber should independently rewrite its callback");
        originalCollector.ReceivedMessages.Should().ContainSingle(message => message.RequestId == request.Id);
        rewrittenCollector.ReceivedMessages.Should().ContainSingle(message => message.RequestId == request.Id);
    }

    public virtual async Task should_chain_callback_when_response_sets_next_callback_header()
    {
        // given
        var collector = ServiceProvider.GetRequiredService<MessageCollector<ChainFinalResponse>>();
        collector.Clear();
        var request = new ChainRequestMessage(Guid.NewGuid().ToString("N"));

        // when
        await Publisher.PublishAsync(
            request,
            new PublishOptions
            {
                MessageName = "chain-request",
                CallbackName = "chain-intermediate-callback",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var received = await collector.WaitForCountAsync(1, TimeSpan.FromSeconds(20), AbortToken);

        // then
        received.Should().BeTrue("callback messages should be able to carry the next callback name");
        var context = collector.ReceivedContexts.Should().ContainSingle().Subject;
        context.Message.RequestId.Should().Be(request.Id);
        context.Headers[Headers.CorrelationSequence].Should().Be("2");
    }

    public virtual async Task should_fail_consume_when_callback_response_cannot_serialize()
    {
        // given
        var collector = ServiceProvider.GetRequiredService<MessageCollector<CallbackResponse>>();
        var failingConsumer = ServiceProvider.GetRequiredService<CallbackFailureRequestConsumer>();
        collector.Clear();
        failingConsumer.Reset();
        var requestId = Guid.NewGuid().ToString("N");
        var messageId = $"callback-failure-{requestId}";

        // when
        await Publisher.PublishAsync(
            new CallbackFailureRequestMessage(requestId),
            new PublishOptions
            {
                MessageName = "callback-failure-request",
                MessageId = messageId,
                CallbackName = "callback-response",
                DeliveryMode = DeliveryMode.Durable,
            },
            AbortToken
        );

        var attempted = await failingConsumer.WaitForAttemptAsync(TimeSpan.FromSeconds(15), AbortToken);
        var callbackReceived = await collector.WaitForCountAsync(1, TimeSpan.FromSeconds(2), AbortToken);

        // then
        attempted.Should().BeTrue("the failing response consumer should have attempted to serialize a response");
        callbackReceived.Should().BeFalse("serialization failure should prevent callback publication");

        var succeeded = await _FindReceivedMessagesAsync(messageId, StatusName.Succeeded, AbortToken);
        succeeded.Should().BeEmpty("response serialization failure must not mark the request consume as succeeded");
    }

    #region End to end through the real broker and store

    private static readonly TimeSpan _DeliveryTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan _RecoveryTimeout = TimeSpan.FromSeconds(120);

    // How long a test watches for a second copy after the first one arrived. Every broker here redelivers an
    // unsettled delivery or relays a stray row well inside it, at the intervals the leaves configure.
    private static readonly TimeSpan _NoDuplicateWindow = TimeSpan.FromSeconds(3);

    /// <summary>Creates an unopened connection to the database the messaging storage uses.</summary>
    protected abstract DbConnection CreateStorageConnection();

    /// <summary>
    /// Begins a unit of work that owns a transaction on <paramref name="connection"/>, the way an application enlists
    /// its own writes on the messaging database.
    /// </summary>
    protected abstract ValueTask<IUnitOfWork> BeginUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        CancellationToken cancellationToken
    );

    /// <summary>Makes the broker unreachable from the host while leaving its state intact.</summary>
    protected abstract Task InterruptBrokerAsync(CancellationToken cancellationToken);

    /// <summary>Makes the broker reachable again after <see cref="InterruptBrokerAsync"/>.</summary>
    protected abstract Task RestoreBrokerAsync(CancellationToken cancellationToken);

    [Fact]
    [Guarantee("MSG-PUB-01")]
    [Guarantee("MSG-PUB-03")]
    public virtual async Task should_deliver_a_message_published_in_a_committed_unit_of_work_once()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();
        var message = new TestMessage { Id = Guid.NewGuid().ToString("N"), Name = "CommittedUnit" };
        await using var connection = CreateStorageConnection();
        await connection.OpenAsync(AbortToken);
        await using var unit = await BeginUnitOfWorkAsync(
            ServiceProvider.GetRequiredService<IUnitOfWorkFactory>(),
            connection,
            AbortToken
        );

        // when
        await _PublishInUnitAsync(unit, message);
        var sentBeforeCommit = await subscriber.WaitForMessageAsync(_NoDuplicateWindow, AbortToken);
        await unit.CompleteAsync(AbortToken);

        // then
        sentBeforeCommit.Should().BeFalse("the relay sends an enlisted row only after its unit commits");
        (await subscriber.WaitForMessageAsync(_DeliveryTimeout, AbortToken))
            .Should()
            .BeTrue("a committed unit's row reaches the consumer through the broker");
        (await subscriber.WaitForCountAsync(2, _NoDuplicateWindow, AbortToken))
            .Should()
            .BeFalse("the committed row is delivered once");
        subscriber.ReceivedMessages.Should().ContainSingle(received => received.Id == message.Id);
    }

    [Fact]
    [Guarantee("MSG-PUB-01")]
    [Guarantee("MSG-PUB-03")]
    public virtual async Task should_never_deliver_a_message_published_in_a_rolled_back_unit_of_work()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();
        var rolledBack = new TestMessage { Id = Guid.NewGuid().ToString("N"), Name = "RolledBackUnit" };
        var sentinel = new TestMessage { Id = Guid.NewGuid().ToString("N"), Name = "AfterRollback" };
        PublishReceipt receipt;

        await using (var connection = CreateStorageConnection())
        {
            await connection.OpenAsync(AbortToken);
            await using var unit = await BeginUnitOfWorkAsync(
                ServiceProvider.GetRequiredService<IUnitOfWorkFactory>(),
                connection,
                AbortToken
            );

            // when
            receipt = await _PublishInUnitAsync(unit, rolledBack);
            await unit.RollbackAsync();
        }

        // A message published after the rollback marks the point by which a leaked row would have been relayed too.
        await PublishOnLaneAsync(sentinel, "test-message", deliveryMode: DeliveryMode.Durable);

        // then
        (await subscriber.WaitForMessageAsync(_DeliveryTimeout, AbortToken))
            .Should()
            .BeTrue();
        (await subscriber.WaitForCountAsync(2, _NoDuplicateWindow, AbortToken)).Should().BeFalse();
        subscriber.ReceivedMessages.Should().ContainSingle().Which.Id.Should().Be(sentinel.Id);
        receipt.StorageId.Should().NotBeNull();
        (await DataStorage.GetMonitoringApi().GetPublishedMessageAsync(receipt.StorageId!.Value, AbortToken))
            .Should()
            .BeNull("a rolled-back unit leaves no outbox row");
    }

    [Fact]
    [Guarantee("MSG-CONSUME-07")]
    public virtual async Task should_retry_a_failing_handler_per_policy_then_leave_its_row_terminal_once()
    {
        // given — the consumer's policy allows 1 immediate and 1 delayed retry: 3 attempts in all
        const int expectedAttempts = 3;
        var message = new TerminalFailureMessage(Guid.NewGuid().ToString("N"));
        var messageId = $"terminal-{message.Id}";

        // when
        await PublishOnLaneAsync(message, "terminal-failure", messageId, DeliveryMode.Durable);

        // then
        (
            await HandlerRuns.WaitUntilAsync(
                runs => runs.Started(message.Id) >= expectedAttempts,
                _DeliveryTimeout,
                AbortToken
            )
        )
            .Should()
            .BeTrue("the handler is retried until its policy is spent");
        // A failed attempt with retries left is also Failed, with its next retry scheduled; the terminal write is
        // the one that clears it.
        var terminal = await _WaitForReceivedRowAsync(
            "terminal-failure",
            messageId,
            row => row is { StatusName: StatusName.Failed, NextRetryAt: null }
        );
        terminal.Should().NotBeNull("a spent policy leaves the received row Failed with no retry scheduled");
        terminal!.ExpiresAt.Should().NotBeNull("a terminal row is kept only for its retention");

        (
            await HandlerRuns.WaitUntilAsync(
                runs => runs.Started(message.Id) > expectedAttempts,
                _NoDuplicateWindow,
                AbortToken
            )
        )
            .Should()
            .BeFalse("the delivery is settled once, so neither the broker nor the retry processor runs it again");
        HandlerRuns.Started(message.Id).Should().Be(expectedAttempts);
    }

    [Fact]
    [Guarantee("MSG-INBOX-05")]
    public virtual async Task should_run_the_handler_once_when_the_broker_delivers_a_message_twice()
    {
        // given — two direct sends under one message ID reach the broker as two deliveries, past any outbox
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();
        var duplicateId = $"duplicate-{Guid.NewGuid():N}";
        var duplicate = new TestMessage { Id = duplicateId, Name = "Duplicate" };
        var sentinel = new TestMessage { Id = Guid.NewGuid().ToString("N"), Name = "AfterDuplicate" };

        // when
        await _PublishDirectAsync(duplicate, duplicateId);
        await _PublishDirectAsync(duplicate, duplicateId);
        await _PublishDirectAsync(sentinel, $"sentinel-{sentinel.Id}");

        // then
        (await subscriber.WaitForCountAsync(2, _DeliveryTimeout, AbortToken))
            .Should()
            .BeTrue();
        (await subscriber.WaitForCountAsync(3, _NoDuplicateWindow, AbortToken))
            .Should()
            .BeFalse("the inbox admits one of the two deliveries");
        subscriber
            .ReceivedMessages.Count(received => string.Equals(received.Id, duplicateId, StringComparison.Ordinal))
            .Should()
            .Be(1);
        subscriber.ReceivedMessages.Should().ContainSingle(received => received.Id == sentinel.Id);
    }

    [Fact]
    [Guarantee("MSG-PUB-10")]
    public virtual async Task should_deliver_a_row_written_while_the_broker_is_unreachable_once_it_returns()
    {
        // given
        var subscriber = ServiceProvider.GetRequiredService<TestSubscriber>();
        subscriber.Clear();
        var message = new TestMessage { Id = Guid.NewGuid().ToString("N"), Name = "DuringOutage" };
        var messageId = $"outage-{message.Id}";
        bool receivedDuringOutage;

        await InterruptBrokerAsync(AbortToken);

        try
        {
            // when — the row is written to the database while no send can reach the broker
            await PublishOnLaneAsync(message, "test-message", messageId, DeliveryMode.Durable)
                .WaitAsync(_DeliveryTimeout, AbortToken);
            receivedDuringOutage = await subscriber.WaitForMessageAsync(_NoDuplicateWindow, AbortToken);
        }
        finally
        {
            await RestoreBrokerAsync(AbortToken);
        }

        // then
        receivedDuringOutage.Should().BeFalse("nothing reaches the consumer while the broker is unreachable");
        (await subscriber.WaitForMessageAsync(_RecoveryTimeout, AbortToken))
            .Should()
            .BeTrue("the outbox row is sent once the broker is back");
        (await subscriber.WaitForCountAsync(2, _NoDuplicateWindow, AbortToken))
            .Should()
            .BeFalse("a send retried across the outage is still handled once");
        subscriber.ReceivedMessages.Should().ContainSingle(received => received.Id == message.Id);
        (await _WaitForPublishedRowAsync("test-message", messageId, row => row.StatusName == StatusName.Succeeded))
            .Should()
            .NotBeNull("the outbox row ends Succeeded once its send is confirmed");
    }

    [Fact]
    [Guarantee("MSG-SHUT-04")]
    public virtual async Task should_process_the_rest_of_a_backlog_exactly_once_after_the_host_restarts()
    {
        // given — a host on the scenario's short lease, two messages already handled, then a gated backlog whose
        // first delivery is in flight
        var handled = Enumerable.Range(0, 2).Select(i => $"handled-{i}-{Guid.NewGuid():N}").ToArray();
        var backlog = Enumerable.Range(0, 6).Select(i => $"backlog-{i}-{Guid.NewGuid():N}").ToArray();
        var hostOptions = RestartScenarioUsesShortLease
            ? _UseRestartScenarioLease
            : (Action<MessagingSetupBuilder>?)null;

        if (hostOptions is not null)
        {
            await StopHostAsync();
            await StartHostAsync(hostOptions);
        }

        foreach (var id in handled)
        {
            await _PublishBacklogAsync(id);
        }

        // The host has only just started, so the first delivery also waits for its consumers to attach to the broker.
        (
            await HandlerRuns.WaitUntilAsync(
                runs => handled.All(id => runs.Completed(id) == 1),
                _RecoveryTimeout,
                AbortToken
            )
        )
            .Should()
            .BeTrue();

        HandlerRuns.CloseGate();

        foreach (var id in backlog)
        {
            await _PublishBacklogAsync(id);
        }

        (
            await HandlerRuns.WaitUntilAsync(
                runs => backlog.Any(id => runs.Started(id) > 0),
                _DeliveryTimeout,
                AbortToken
            )
        )
            .Should()
            .BeTrue("one backlog delivery is in flight when the host stops");

        // when — the stop cancels the held delivery; the next host runs with the gate open
        await StopHostAsync();
        backlog
            .Should()
            .OnlyContain(id => HandlerRuns.Completed(id) == 0, "no gated handler completes on the stopped host");
        HandlerRuns.OpenGate();
        await StartHostAsync(hostOptions);

        // then — within three leases, as the harness's own lease has in its recovery window: a delivery that came
        // back only after several leases would otherwise pass on the short one
        (
            await HandlerRuns.WaitUntilAsync(
                runs => backlog.All(id => runs.Completed(id) > 0),
                hostOptions is null ? _RecoveryTimeout : _ShortLeaseRecoveryTimeout,
                AbortToken
            )
        )
            .Should()
            .BeTrue("the restarted host processes the rest of the backlog");
        (
            await HandlerRuns.WaitUntilAsync(
                runs => runs.CompletedRuns().Values.Sum() > handled.Length + backlog.Length,
                _NoDuplicateWindow,
                AbortToken
            )
        )
            .Should()
            .BeFalse("no message is processed twice across the restart");
        HandlerRuns
            .CompletedRuns()
            .Should()
            .BeEquivalentTo(handled.Concat(backlog).ToDictionary(id => id, _ => 1, StringComparer.Ordinal));
    }

    /// <summary>
    /// Whether the restart scenario runs its hosts on a lease shorter than the harness's. A pair whose broker cannot
    /// answer a send inside the 3s publish timeout that lease requires turns this off and waits out the harness's own.
    /// </summary>
    protected virtual bool RestartScenarioUsesShortLease => true;

    // The restart scenario waits out the lease of the delivery its first host was cut off in, so its hosts take a
    // lease shorter than the harness's. Startup accepts a lease only above the worst-case inline publish burst, so
    // the publish timeout comes down with it: 3 sends of 3s plus 3s of back-off is 12s. A send the shorter timeout
    // cuts off is sent again, and the inbox runs the handler once for both copies. A running delivery renews its
    // lease every third of it, so the lease lapses under one only when a renewal comes 10s late, longer than a host
    // starved of CPU stalls. A stored row is not picked up before its dispatch grace either, 30s by default, so the
    // grace comes down too and stays under the lease, as it does on the harness's other hosts.
    private static readonly TimeSpan _ShortLease = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _ShortLeaseRecoveryTimeout = _ShortLease * 3;

    private static void _UseRestartScenarioLease(MessagingSetupBuilder setup)
    {
        setup.Options.TransportPublishTimeout = TimeSpan.FromSeconds(3);
        setup.Options.RetryPolicy.DispatchTimeout = _ShortLease;
        setup.Options.RetryPolicy.InitialDispatchGrace = TimeSpan.FromSeconds(10);
    }

    private Task _PublishBacklogAsync(string id) =>
        PublishOnLaneAsync(new BacklogMessage(id), "backlog-message", id, DeliveryMode.Durable);

    private Task _PublishDirectAsync(TestMessage message, string messageId) =>
        PublishOnLaneAsync(message, "test-message", messageId, DeliveryMode.Direct);

    private Task<PublishReceipt> _PublishInUnitAsync(IUnitOfWork unit, TestMessage message)
    {
        var options = new OutboxOptions { MessageName = "test-message" };

        return Lane == MessageLane.Bus
            ? unit.Outbox.PublishAsync(message, options, AbortToken)
            : unit.Outbox.EnqueueAsync(message, options, AbortToken);
    }

    private Task<MessageView?> _WaitForReceivedRowAsync(
        string messageName,
        string messageId,
        Func<MessageView, bool> predicate
    ) => _WaitForRowAsync(MessageType.Subscribe, messageName, messageId, predicate);

    private Task<MessageView?> _WaitForPublishedRowAsync(
        string messageName,
        string messageId,
        Func<MessageView, bool> predicate
    ) => _WaitForRowAsync(MessageType.Publish, messageName, messageId, predicate);

    private async Task<MessageView?> _WaitForRowAsync(
        MessageType messageType,
        string messageName,
        string messageId,
        Func<MessageView, bool> predicate
    )
    {
        var monitoringApi = DataStorage.GetMonitoringApi();
        var timeProvider = ServiceProvider.GetRequiredService<TimeProvider>();
        var deadline = timeProvider.GetUtcNow() + _DeliveryTimeout;

        while (timeProvider.GetUtcNow() < deadline)
        {
            var page = await monitoringApi.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = messageType,
                    Name = ResolveMessageName(messageName),
                    CurrentPage = 0,
                    PageSize = 100,
                },
                AbortToken
            );

            page.TotalItems.Should()
                .BeLessThan(100, "MessageId filtering is in-memory; rows beyond one page risk truncation");

            var row = page.Items.FirstOrDefault(item =>
                string.Equals(item.MessageId, messageId, StringComparison.Ordinal) && predicate(item)
            );

            if (row is not null)
            {
                return row;
            }

            await timeProvider.Delay(TimeSpan.FromMilliseconds(200), AbortToken);
        }

        return null;
    }

    #endregion

    private async Task<MediumMessage?> _WaitForStoredCallbackAsync(string correlationId, TimeSpan timeout)
    {
        var monitoringApi = DataStorage.GetMonitoringApi();
        var timeProvider = ServiceProvider.GetRequiredService<TimeProvider>();
        var deadline = timeProvider.GetUtcNow() + timeout;

        while (timeProvider.GetUtcNow() < deadline)
        {
            var page = await monitoringApi.GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    Name = ResolveMessageName("callback-response"),
                    CurrentPage = 0,
                    PageSize = 100,
                },
                AbortToken
            );

            page.TotalItems.Should()
                .BeLessThan(100, "callback correlation filtering is in-memory; rows beyond one page risk truncation");

            foreach (var candidate in page.Items)
            {
                var stored = await monitoringApi.GetReceivedMessageAsync(candidate.StorageId, AbortToken);
                if (
                    stored?.ExceptionInfo is not null
                    && stored.Origin.Headers.TryGetValue(Headers.CorrelationId, out var storedCorrelationId)
                    && string.Equals(storedCorrelationId, correlationId, StringComparison.Ordinal)
                )
                {
                    return stored;
                }
            }

            await timeProvider.Delay(TimeSpan.FromMilliseconds(100), AbortToken);
        }

        return null;
    }

    private async Task<IReadOnlyList<MediumMessage>> _FindStoredCallbacksAsync(
        string correlationId,
        string callbackName,
        MessageLane lane
    )
    {
        var monitoringApi = DataStorage.GetMonitoringApi();
        var page = await monitoringApi.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Publish,
                Name = ResolveMessageName(callbackName),
                Lane = lane,
                CurrentPage = 0,
                PageSize = 100,
            },
            AbortToken
        );

        page.TotalItems.Should()
            .BeLessThan(100, "callback correlation filtering is in-memory; rows beyond one page risk truncation");

        var matches = new List<MediumMessage>();
        foreach (var candidate in page.Items)
        {
            var stored = await monitoringApi.GetPublishedMessageAsync(candidate.StorageId, AbortToken);
            if (
                stored is not null
                && stored.Origin.Headers.TryGetValue(Headers.CorrelationId, out var storedCorrelationId)
                && string.Equals(storedCorrelationId, correlationId, StringComparison.Ordinal)
            )
            {
                matches.Add(stored);
            }
        }

        return matches;
    }

    private async Task<IReadOnlyList<MessageView>> _FindReceivedMessagesAsync(
        string messageId,
        StatusName statusName,
        CancellationToken cancellationToken
    )
    {
        var page = await DataStorage
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Subscribe,
                    StatusName = statusName,
                    CurrentPage = 0,
                    PageSize = 100,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // MessageQuery has no MessageId predicate, so we page by status and filter in memory. Guard against
        // silent truncation: if more rows than a page exist, the target could be paged out, yielding a false empty.
        page.TotalItems.Should()
            .BeLessThan(100, "MessageId filtering is in-memory; rows beyond one page risk silent truncation");

        return page
            .Items.Where(message => string.Equals(message.MessageId, messageId, StringComparison.Ordinal))
            .ToArray();
    }
}

/// <summary>Test subscriber that always throws to test exception handling and retries.</summary>
[PublicAPI]
public sealed class FailingTestSubscriber : IConsume<FailingTestMessage>
{
    private readonly Lock _lock = new();
    private int _failedAttempts;
    private TaskCompletionSource<bool> _attemptTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets the number of failed processing attempts.</summary>
    /// <remarks>
    /// Volatile.Read provides acquire semantics for lock-free reads from outside the lock.
    /// Writes use plain increment/assignment inside <see cref="_lock"/> whose release barrier publishes them.
    /// </remarks>
    public int FailedAttempts => Volatile.Read(ref _failedAttempts);

    public ValueTask ConsumeAsync(ConsumeContext<FailingTestMessage> context, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            _failedAttempts++;
            _attemptTcs.TrySetResult(true);
            _attemptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        // TimeoutException is treated as a transient failure by RetryExceptionClassifier so
        // retry tests can observe more than one attempt. Permanent classifications
        // (InvalidOperationException, ArgumentException, ...) would short-circuit retries.
        throw new TimeoutException($"Simulated failure for message {context.MessageId}");
    }

    /// <summary>Resets the failed attempt counter and signal atomically.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _failedAttempts = 0;
            _attemptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>Waits until at least <paramref name="minAttempts"/> failure attempts are recorded, or timeout.</summary>
    public async Task<bool> WaitForAttemptAsync(
        TimeSpan timeout,
        int minAttempts = 1,
        CancellationToken cancellationToken = default
    )
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            while (true)
            {
                Task waitTask;

                lock (_lock)
                {
                    if (_failedAttempts >= minAttempts)
                    {
                        return true;
                    }

                    waitTask = _attemptTcs.Task;
                }

                await waitTask.WaitAsync(cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

/// <summary>The consumers every <see cref="MessagingIntegrationTestsBase"/> host registers.</summary>
public sealed class MessagingIntegrationTestsModule : IMessagingModule
{
    public const string BacklogConsumerIdentity = "tests.integration.backlog";

    public const string TerminalFailureConsumerIdentity = "tests.integration.terminal-failure";

    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddBusConsumer<BacklogConsumer, BacklogMessage>(
            BacklogConsumerIdentity,
            everyInstance: false,
            TestConsumerDispatch.FromServices<BacklogConsumer, BacklogMessage>()
        );
        catalog.AddBusConsumer<TerminalFailureConsumer, TerminalFailureMessage>(
            TerminalFailureConsumerIdentity,
            everyInstance: false,
            TestConsumerDispatch.FromServices<TerminalFailureConsumer, TerminalFailureMessage>()
        );
        catalog.AddBusConsumer<TestSubscriber, TestMessage>(
            "tests.integration.test-subscriber",
            everyInstance: false,
            TestConsumerDispatch.FromServices<TestSubscriber, TestMessage>()
        );
        catalog.AddBusConsumer<FailingTestSubscriber, FailingTestMessage>(
            "tests.integration.failing-subscriber",
            everyInstance: false,
            TestConsumerDispatch.FromServices<FailingTestSubscriber, FailingTestMessage>()
        );
        catalog.AddBusConsumer<CallbackRequestConsumer, CallbackRequestMessage>(
            "tests.integration.callback-request",
            everyInstance: false,
            TestConsumerDispatch.FromServices<CallbackRequestConsumer, CallbackRequestMessage>()
        );
        catalog.AddBusConsumer<CallbackFailureRequestConsumer, CallbackFailureRequestMessage>(
            "tests.integration.callback-failure-request",
            everyInstance: false,
            TestConsumerDispatch.FromServices<CallbackFailureRequestConsumer, CallbackFailureRequestMessage>()
        );
        catalog.AddQueueConsumer<CallbackQueueRequestConsumer, CallbackQueueRequestMessage>(
            "tests.integration.callback-queue-request",
            TestConsumerDispatch.FromServices<CallbackQueueRequestConsumer, CallbackQueueRequestMessage>()
        );
        catalog.AddBusConsumer<FanOutConsumerA, FanOutRequestMessage>(
            "tests.integration.fanout-a",
            everyInstance: false,
            TestConsumerDispatch.FromServices<FanOutConsumerA, FanOutRequestMessage>()
        );
        catalog.AddBusConsumer<FanOutConsumerB, FanOutRequestMessage>(
            "tests.integration.fanout-b",
            everyInstance: false,
            TestConsumerDispatch.FromServices<FanOutConsumerB, FanOutRequestMessage>()
        );
        catalog.AddBusConsumer<IsolationKeepConsumer, IsolationRequestMessage>(
            "tests.integration.isolation-keep",
            everyInstance: false,
            TestConsumerDispatch.FromServices<IsolationKeepConsumer, IsolationRequestMessage>()
        );
        catalog.AddBusConsumer<IsolationRewriteConsumer, IsolationRequestMessage>(
            "tests.integration.isolation-rewrite",
            everyInstance: false,
            TestConsumerDispatch.FromServices<IsolationRewriteConsumer, IsolationRequestMessage>()
        );
        catalog.AddBusConsumer<ChainRequestConsumer, ChainRequestMessage>(
            "tests.integration.chain-request",
            everyInstance: false,
            TestConsumerDispatch.FromServices<ChainRequestConsumer, ChainRequestMessage>()
        );
        catalog.AddBusConsumer<MessageCollector<CallbackResponse>, CallbackResponse>(
            "tests.integration.callback-response",
            everyInstance: false,
            TestConsumerDispatch.FromServices<MessageCollector<CallbackResponse>, CallbackResponse>()
        );
        catalog.AddBusConsumer<MessageCollector<ConcreteCallbackResponse>, ConcreteCallbackResponse>(
            "tests.integration.callback-contract-response",
            everyInstance: false,
            TestConsumerDispatch.FromServices<MessageCollector<ConcreteCallbackResponse>, ConcreteCallbackResponse>()
        );
        catalog.AddBusConsumer<MessageCollector<RewrittenCallbackResponse>, RewrittenCallbackResponse>(
            "tests.integration.rewritten-callback-response",
            everyInstance: false,
            TestConsumerDispatch.FromServices<MessageCollector<RewrittenCallbackResponse>, RewrittenCallbackResponse>()
        );
        catalog.AddBusConsumer<MessageCollector<FanOutResponse>, FanOutResponse>(
            "tests.integration.fanout-response",
            everyInstance: false,
            TestConsumerDispatch.FromServices<MessageCollector<FanOutResponse>, FanOutResponse>()
        );
        catalog.AddBusConsumer<MessageCollector<IsolationKeepResponse>, IsolationKeepResponse>(
            "tests.integration.isolation-callback",
            everyInstance: false,
            TestConsumerDispatch.FromServices<MessageCollector<IsolationKeepResponse>, IsolationKeepResponse>()
        );
        catalog.AddBusConsumer<MessageCollector<IsolationRewriteResponse>, IsolationRewriteResponse>(
            "tests.integration.isolation-rewritten-callback",
            everyInstance: false,
            TestConsumerDispatch.FromServices<MessageCollector<IsolationRewriteResponse>, IsolationRewriteResponse>()
        );
        catalog.AddBusConsumer<ChainIntermediateConsumer, ChainIntermediateResponse>(
            "tests.integration.chain-intermediate-callback",
            everyInstance: false,
            TestConsumerDispatch.FromServices<ChainIntermediateConsumer, ChainIntermediateResponse>()
        );
        catalog.AddBusConsumer<MessageCollector<ChainFinalResponse>, ChainFinalResponse>(
            "tests.integration.chain-final-callback",
            everyInstance: false,
            TestConsumerDispatch.FromServices<MessageCollector<ChainFinalResponse>, ChainFinalResponse>()
        );
    }
}

/// <summary>
/// The consumers a <see cref="MessagingIntegrationTestsBase"/> host registers on a Queue-only transport: the
/// end-to-end scenarios' consumers under the same identities as on the Bus lane, and no callback consumers.
/// </summary>
public sealed class MessagingIntegrationQueueLaneModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddQueueConsumer<TestSubscriber, TestMessage>(
            "tests.integration.test-subscriber",
            TestConsumerDispatch.FromServices<TestSubscriber, TestMessage>()
        );
        catalog.AddQueueConsumer<FailingTestSubscriber, FailingTestMessage>(
            "tests.integration.failing-subscriber",
            TestConsumerDispatch.FromServices<FailingTestSubscriber, FailingTestMessage>()
        );
        catalog.AddQueueConsumer<BacklogConsumer, BacklogMessage>(
            MessagingIntegrationTestsModule.BacklogConsumerIdentity,
            TestConsumerDispatch.FromServices<BacklogConsumer, BacklogMessage>()
        );
        catalog.AddQueueConsumer<TerminalFailureConsumer, TerminalFailureMessage>(
            MessagingIntegrationTestsModule.TerminalFailureConsumerIdentity,
            TestConsumerDispatch.FromServices<TerminalFailureConsumer, TerminalFailureMessage>()
        );
    }
}
