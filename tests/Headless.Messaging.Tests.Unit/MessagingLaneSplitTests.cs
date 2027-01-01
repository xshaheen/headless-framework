// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class MessagingLaneSplitTests : TestBase
{
    [Fact]
    public void should_stamp_bus_lane_when_consumer_is_declared_on_bus()
    {
        var services = new ServiceCollection();

        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<TestMessage>("events.orders"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(setup => setup.AddConsumer<TestBusConsumer>());

        var metadata = services.BuildServiceProvider().GetRequiredService<ConsumerRegistry>().GetAll().Single();

        metadata.Lane.Should().Be(MessageLane.Bus);
        metadata.MessageName.Should().Be("events.orders");
    }

    [Fact]
    public void should_stamp_queue_lane_when_consumer_is_declared_on_queue()
    {
        var services = new ServiceCollection();

        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<TestMessage>("jobs.orders"), MessageLanes.Queue)
        );
        services.AddHeadlessMessaging(setup => setup.AddConsumer<TestQueueConsumer>());

        var metadata = services.BuildServiceProvider().GetRequiredService<ConsumerRegistry>().GetAll().Single();

        metadata.Lane.Should().Be(MessageLane.Queue);
        metadata.MessageName.Should().Be("jobs.orders");
    }

    [Fact]
    public void should_allow_same_topic_subscription_across_different_lanes_when_consumer_registry()
    {
        var registry = new ConsumerRegistry();

        registry.Register(
            new ConsumerMetadata(
                typeof(TestMessage),
                typeof(TestBusConsumer),
                "orders",
                1,
                Lane: MessageLane.Bus,
                ConsumerIdentity: "tests.lane-split.bus-registry",
                MessageContractVersion: "v1"
            )
        );
        registry.Register(
            new ConsumerMetadata(
                typeof(TestMessage),
                typeof(TestQueueConsumer),
                "orders",
                1,
                Lane: MessageLane.Queue,
                ConsumerIdentity: "tests.lane-split.queue-registry",
                MessageContractVersion: "v1"
            )
        );

        registry.GetAll().Should().HaveCount(2);
    }

    [Fact]
    public async Task should_fail_when_bootstrap_queue_consumer_has_no_queue_transport()
    {
        var services = new ServiceCollection();
        var registry = new ConsumerRegistry();
        registry.Register(
            new ConsumerMetadata(
                typeof(TestMessage),
                typeof(TestQueueConsumer),
                "jobs.orders",
                1,
                Lane: MessageLane.Queue,
                ConsumerIdentity: "tests.lane-split.queue-bootstrap-failure",
                MessageContractVersion: "v1"
            )
        );

        services.AddSingleton(new MessagingMarkerService("Messaging"));
        services.AddSingleton(new MessageQueueMarkerService("TestTransport"));
        services.AddSingleton(new MessageStorageMarkerService("TestStorage"));
        services.AddSingleton<IConsumerRegistry>(registry);
        services.AddSingleton(registry);
        _AddCapabilityModel(
            services,
            MessagingProviderCapabilities.Transport(
                "BusOnly",
                [MessageLane.Bus],
                supportsIndependentLaneTopology: true
            ),
            _StorageCapabilities()
        );

        await using var provider = services.BuildServiceProvider();

        await using var bootstrapper = new Bootstrapper(
            provider,
            Options.Create(new MessagingOptions()),
            NullLogger<IBootstrapper>.Instance
        );

        var act = () => bootstrapper.BootstrapAsync(AbortToken);

        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Queue*unsupported*");
    }

    [Fact]
    public async Task should_fail_when_bootstrap_bus_consumer_has_no_bus_transport()
    {
        var services = new ServiceCollection();
        var registry = new ConsumerRegistry();
        registry.Register(
            new ConsumerMetadata(
                typeof(TestMessage),
                typeof(TestBusConsumer),
                "events.orders",
                1,
                Lane: MessageLane.Bus,
                ConsumerIdentity: "tests.lane-split.bus-bootstrap-failure",
                MessageContractVersion: "v1"
            )
        );

        // Register only the high-level markers; no IBusTransport and no ITransport so the legacy
        // adapter cannot kick in either. The bootstrapper must surface a per-lane error naming the
        // unsupported lane.
        services.AddSingleton(new MessagingMarkerService("Messaging"));
        services.AddSingleton(new MessageQueueMarkerService("TestTransport"));
        services.AddSingleton(new MessageStorageMarkerService("TestStorage"));
        services.AddSingleton<IConsumerRegistry>(registry);
        services.AddSingleton(registry);
        _AddCapabilityModel(
            services,
            MessagingProviderCapabilities.Transport(
                "QueueOnly",
                [MessageLane.Queue],
                supportsIndependentLaneTopology: true
            ),
            _StorageCapabilities()
        );

        await using var provider = services.BuildServiceProvider();

        await using var bootstrapper = new Bootstrapper(
            provider,
            Options.Create(new MessagingOptions()),
            NullLogger<IBootstrapper>.Instance
        );

        var act = () => bootstrapper.BootstrapAsync(AbortToken);

        await act.Should().ThrowAsync<MessagingConfigurationException>().WithMessage("*Bus*unsupported*");
    }

    [Fact]
    public async Task should_not_require_bus_transport_for_queue_only_consumer_when_bootstrap()
    {
        var services = new ServiceCollection();
        var registry = new ConsumerRegistry();
        registry.Register(
            new ConsumerMetadata(
                typeof(TestMessage),
                typeof(TestQueueConsumer),
                "jobs.orders",
                1,
                Lane: MessageLane.Queue,
                ConsumerIdentity: "tests.lane-split.queue-bootstrap",
                MessageContractVersion: "v1"
            )
        );

        services.AddSingleton(new MessagingMarkerService("Messaging"));
        services.AddSingleton(new MessageQueueMarkerService("QueueOnlyTransport"));
        services.AddSingleton(new MessageStorageMarkerService("TestStorage"));
        services.AddSingleton<IConsumerRegistry>(registry);
        services.AddSingleton(registry);
        services.AddSingleton(Substitute.For<IQueueTransport>());
        services.AddSingleton(Substitute.For<IBus>());
        _AddCapabilityModel(
            services,
            MessagingProviderCapabilities.Transport(
                "QueueOnly",
                [MessageLane.Queue],
                supportsIndependentLaneTopology: true
            ),
            _StorageCapabilities()
        );

        await using var provider = services.BuildServiceProvider();

        await using var bootstrapper = new Bootstrapper(
            provider,
            Options.Create(new MessagingOptions()),
            NullLogger<IBootstrapper>.Instance
        );

        await bootstrapper.BootstrapAsync(AbortToken);
    }

    [Fact]
    public void should_register_generic_publishers_for_queue_only_transport_when_add_headless_messaging()
    {
        var services = new ServiceCollection();

        services.AddHeadlessMessaging(setup => setup.RegisterExtension(new QueueOnlyMessagingExtension()));

        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IQueue));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IBus));
    }

    [Fact]
    public void should_register_generic_publishers_for_bus_only_transport_when_add_headless_messaging()
    {
        var services = new ServiceCollection();

        services.AddHeadlessMessaging(setup => setup.RegisterExtension(new BusOnlyMessagingExtension()));

        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IBus));
        services.Should().Contain(descriptor => descriptor.ServiceType == typeof(IQueue));
    }

    [Fact]
    public async Task should_throw_publisher_sent_failed_when_bus_publish_transport_reports_failure()
    {
        // given
        await using var transport = new FailingBusTransport();
        var bus = _CreateBus(transport);

        // when
        var act = () =>
            bus.PublishAsync(
                SignalTopic.FromRuntimeName<TestMessage>("events.orders"),
                new TestMessage(),
                new PublishOptions { DeliveryMode = DeliveryMode.Direct },
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<MessageSendFailedException>();
    }

    [Fact]
    public async Task should_request_bus_lane_from_factory_and_trace_prepared_lane_when_bus_publish()
    {
        // given
        var publishRequestFactory = Substitute.For<IMessagePublishRequestFactory>();
        publishRequestFactory
            .Create(
                Arg.Any<object?>(),
                typeof(TestMessage),
                "events.orders",
                Arg.Any<PublishOptions?>(),
                Arg.Any<TimeSpan?>(),
                MessageLane.Bus
            )
            .Returns(_CreatePreparedPublishMessage("events.prepared", MessageLane.Bus));

        await using var transport = new CapturingBusTransport();
        var activities = new ConcurrentBag<Activity>();
        using var listener = _CreatePublishActivityListener(activities);
        var bus = _CreateBus(transport, publishRequestFactory);

        // when
        await bus.PublishAsync(
            SignalTopic.FromRuntimeName<TestMessage>("events.orders"),
            new TestMessage(),
            new PublishOptions { DeliveryMode = DeliveryMode.Direct },
            cancellationToken: AbortToken
        );

        // then
        _ = publishRequestFactory
            .Received(1)
            .Create(
                Arg.Any<object?>(),
                typeof(TestMessage),
                "events.orders",
                Arg.Any<PublishOptions?>(),
                Arg.Is<TimeSpan?>(delay => delay == null),
                MessageLane.Bus
            );
        transport.LastMessage!.Value.Name.Should().Be("events.prepared");
        // Scope the match to THIS test's destination: the listener is process-global, so other parallel tests
        // creating message.publish activities must not break the Single.
        var publishActivity = activities.Single(a =>
            string.Equals(a.OperationName, "message.publish", StringComparison.Ordinal)
            && Equals(a.GetTagItem("messaging.destination.name"), "events.prepared")
        );
        publishActivity.GetTagItem(MessagingTags.Lane).Should().Be("bus");
    }

    [Fact]
    public async Task should_throw_publisher_sent_failed_when_queue_enqueue_transport_reports_failure()
    {
        // given
        await using var transport = new FailingQueueTransport();
        var queue = _CreateQueue(transport);

        // when
        var act = () =>
            queue.EnqueueAsync(
                SignalTopic.FromRuntimeName<TestMessage>("events.orders"),
                new TestMessage(),
                new QueueOptions { DeliveryMode = DeliveryMode.Direct },
                cancellationToken: AbortToken
            );

        // then
        await act.Should().ThrowAsync<MessageSendFailedException>();
    }

    [Fact]
    public async Task should_request_queue_lane_from_factory_and_trace_prepared_lane_when_queue_enqueue()
    {
        // given
        var publishRequestFactory = Substitute.For<IMessagePublishRequestFactory>();
        publishRequestFactory
            .Create(
                Arg.Any<object?>(),
                typeof(TestMessage),
                "events.orders",
                Arg.Any<QueueOptions?>(),
                Arg.Any<TimeSpan?>(),
                MessageLane.Queue
            )
            .Returns(_CreatePreparedPublishMessage("jobs.prepared", MessageLane.Queue));

        await using var transport = new CapturingQueueTransport();
        var activities = new ConcurrentBag<Activity>();
        using var listener = _CreatePublishActivityListener(activities);
        var queue = _CreateQueue(transport, publishRequestFactory);

        // when
        await queue.EnqueueAsync(
            SignalTopic.FromRuntimeName<TestMessage>("events.orders"),
            new TestMessage(),
            new QueueOptions { DeliveryMode = DeliveryMode.Direct },
            cancellationToken: AbortToken
        );

        // then
        _ = publishRequestFactory
            .Received(1)
            .Create(
                Arg.Any<object?>(),
                typeof(TestMessage),
                "events.orders",
                Arg.Any<QueueOptions?>(),
                Arg.Is<TimeSpan?>(delay => delay == null),
                MessageLane.Queue
            );
        transport.LastMessage!.Value.Name.Should().Be("jobs.prepared");
        // Scope the match to THIS test's destination: the listener is process-global, so other parallel tests
        // creating message.publish activities must not break the Single.
        var publishActivity = activities.Single(a =>
            string.Equals(a.OperationName, "message.publish", StringComparison.Ordinal)
            && Equals(a.GetTagItem("messaging.destination.name"), "jobs.prepared")
        );
        publishActivity.GetTagItem(MessagingTags.Lane).Should().Be("queue");
    }

    private static IBus _CreateBus(IBusTransport transport, IMessagePublishRequestFactory? publishRequestFactory = null)
    {
        var optionsAccessor = Options.Create(new MessagingOptions());
        var serializer = new JsonUtf8Serializer(optionsAccessor);
        publishRequestFactory ??= _CreatePublishRequestFactory(optionsAccessor);
        var pipeline = new PublishMiddlewarePipeline(new ServiceCollection().BuildServiceProvider());

        return new Bus(serializer, transport, publishRequestFactory, pipeline, TimeProvider.System);
    }

    private static IQueue _CreateQueue(
        IQueueTransport transport,
        IMessagePublishRequestFactory? publishRequestFactory = null
    )
    {
        var optionsAccessor = Options.Create(new MessagingOptions());
        var serializer = new JsonUtf8Serializer(optionsAccessor);
        publishRequestFactory ??= _CreatePublishRequestFactory(optionsAccessor);
        var pipeline = new PublishMiddlewarePipeline(new ServiceCollection().BuildServiceProvider());

        return new Queue(serializer, transport, publishRequestFactory, pipeline, TimeProvider.System);
    }

    private static IMessagePublishRequestFactory _CreatePublishRequestFactory(
        IOptions<MessagingOptions> optionsAccessor
    )
    {
        return new MessagePublishRequestFactory(
            new SequentialGuidGenerator(SequentialGuidType.SqlServer),
            TimeProvider.System,
            optionsAccessor,
            new ConsumerRegistry(),
            new NullCurrentTenant()
        );
    }

    private static PreparedPublishMessage _CreatePreparedPublishMessage(string messageName, MessageLane lane)
    {
        return new()
        {
            MessageName = messageName,
            PublishAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            Message = new Message(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [Headers.MessageId] = Guid.NewGuid().ToString(),
                    [Headers.MessageName] = messageName,
                },
                new TestMessage()
            ),
            Lane = lane,
            DeclaredMessageType = typeof(TestMessage),
            ConcreteMessageType = typeof(TestMessage),
        };
    }

    [Fact]
    public void should_treat_bus_and_queue_with_same_topic_subscription_as_distinct_when_descriptor_comparer()
    {
        var comparer = new ConsumerExecutorDescriptorComparer(NullLogger<ConsumerExecutorDescriptorComparer>.Instance);

        var busDescriptor = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
        };
        var queueDescriptor = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Queue,
        };

        comparer.Equals(busDescriptor, queueDescriptor).Should().BeFalse();
        comparer.GetHashCode(busDescriptor).Should().NotBe(comparer.GetHashCode(queueDescriptor));
    }

    [Fact]
    public void should_treat_same_topic_subscription_and_lane_as_equal_when_descriptor_comparer()
    {
        var comparer = new ConsumerExecutorDescriptorComparer(NullLogger<ConsumerExecutorDescriptorComparer>.Instance);

        var first = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
        };
        var second = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
        };

        comparer.Equals(first, second).Should().BeTrue();
        comparer.GetHashCode(first).Should().Be(comparer.GetHashCode(second));
    }

    [Fact]
    public void should_keep_descriptors_on_different_transports_distinct_and_treat_transport_name_case_insensitively()
    {
        var comparer = new ConsumerExecutorDescriptorComparer(NullLogger<ConsumerExecutorDescriptorComparer>.Instance);

        var defaultTransport = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
            TransportName = null,
        };
        var partnerLower = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
            TransportName = "partner",
        };
        var partnerUpper = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
            TransportName = "PARTNER",
        };

        comparer.Equals(defaultTransport, partnerLower).Should().BeFalse();
        new[] { defaultTransport, partnerLower }.Distinct(comparer).Should().HaveCount(2);
        comparer.Equals(partnerLower, partnerUpper).Should().BeTrue();
        comparer.GetHashCode(partnerLower).Should().Be(comparer.GetHashCode(partnerUpper));
        new[] { partnerLower, partnerUpper }.Distinct(comparer).Should().ContainSingle();
    }

    [Fact]
    public void should_compare_message_name_case_insensitively_and_subscription_name_case_sensitively_with_consistent_hashes()
    {
        var logger = new RecordingLogger();
        var comparer = new ConsumerExecutorDescriptorComparer(logger);

        var lowerMessage = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
        };
        var mixedMessage = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "Orders.Created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
        };
        var upperSubscription = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestBusConsumer),
            MessageName = "orders.created",
            SubscriptionName = "Workers",
            Lane = MessageLane.Bus,
        };
        var conflictingConsumer = new ConsumerExecutorDescriptor
        {
            ConsumerType = typeof(TestQueueConsumer),
            MessageName = "orders.created",
            SubscriptionName = "workers",
            Lane = MessageLane.Bus,
        };

        comparer.Equals(lowerMessage, mixedMessage).Should().BeTrue();
        comparer.GetHashCode(lowerMessage).Should().Be(comparer.GetHashCode(mixedMessage));
        new[] { lowerMessage, mixedMessage }.Distinct(comparer).Should().ContainSingle();

        comparer.Equals(lowerMessage, upperSubscription).Should().BeFalse();
        new[] { lowerMessage, upperSubscription }.Distinct(comparer).Should().HaveCount(2);

        comparer.Equals(lowerMessage, lowerMessage).Should().BeTrue();
        comparer.Equals(null, null).Should().BeTrue();
        logger.LoggedEvents.Should().BeEmpty();

        comparer.Equals(lowerMessage, conflictingConsumer).Should().BeTrue();
        logger.LoggedEvents.Should().ContainSingle(e => e.Name == "ConsumerDuplicates");
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<EventId> LoggedEvents { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            LoggedEvents.Add(eventId);
        }
    }

    private sealed record TestMessage;

    [BusConsumer("tests.lane-split.bus")]
    private sealed class TestBusConsumer : IConsume<TestMessage>
    {
        public ValueTask<Result> ConsumeAsync(ConsumeContext<TestMessage> context, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(Result.Success);
        }
    }

    [QueueConsumer("tests.lane-split.queue")]
    private sealed class TestQueueConsumer : IConsume<TestMessage>
    {
        public ValueTask<Result> ConsumeAsync(ConsumeContext<TestMessage> context, CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(Result.Success);
        }
    }

    private sealed class FixedStorageTableNames : IStorageTableNames
    {
        public string GetPublishedTableName()
        {
            return "published";
        }

        public string GetReceivedTableName()
        {
            return "received";
        }
    }

    private static MessagingProviderCapabilities _StorageCapabilities()
    {
        return MessagingProviderCapabilities.Storage(
            "TestStorage",
            [MessageLane.Bus, MessageLane.Queue],
            supportsDelayedScheduling: true,
            inboxGuarantee: InboxGuarantee.Transactional
        );
    }

    private static void _AddCapabilityModel(
        IServiceCollection services,
        params MessagingProviderCapabilities[] capabilities
    )
    {
        var model = MessagingCapabilityModel.Compose(capabilities);
        services.AddSingleton(model);
        services.AddSingleton<IMessageMetadataRegistry>(new MessageMetadataRegistry([]));
        services.AddSingleton<IMessagingCapabilityModel>(model);
        services.AddSingleton<IMessageCapabilityGate>(model);
        services.AddSingleton<IStorageTableNames, FixedStorageTableNames>();
    }

    private sealed class QueueOnlyMessagingExtension : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton(new MessageQueueMarkerService("QueueOnly"));
            services.AddSingleton(new MessageStorageMarkerService("TestStorage"));
            services.AddMessagingProviderCapabilities(
                MessagingProviderCapabilities.Transport(
                    "QueueOnly",
                    [MessageLane.Queue],
                    supportsIndependentLaneTopology: true
                )
            );
            services.AddMessagingProviderCapabilities(_StorageCapabilities());
            services.AddSingleton<IStorageTableNames, FixedStorageTableNames>();
            services.AddSingleton<IQueueTransport, CapturingQueueTransport>();
        }
    }

    private sealed class BusOnlyMessagingExtension : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton(new MessageQueueMarkerService("BusOnly"));
            services.AddSingleton(new MessageStorageMarkerService("TestStorage"));
            services.AddMessagingProviderCapabilities(
                MessagingProviderCapabilities.Transport(
                    "BusOnly",
                    [MessageLane.Bus],
                    supportsIndependentLaneTopology: true
                )
            );
            services.AddMessagingProviderCapabilities(_StorageCapabilities());
            services.AddSingleton<IStorageTableNames, FixedStorageTableNames>();
            services.AddSingleton<IBusTransport, CapturingBusTransport>();
        }
    }

    private sealed class FailingBusTransport : IBusTransport
    {
        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(OperateResult.Failed(new Exception("bus boom")));
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingQueueTransport : IQueueTransport
    {
        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(OperateResult.Failed(new Exception("queue boom")));
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingBusTransport : IBusTransport
    {
        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public TransportMessage? LastMessage { get; private set; }

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            LastMessage = message;
            return Task.FromResult(OperateResult.Success);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CapturingQueueTransport : IQueueTransport
    {
        public BrokerAddress BrokerAddress { get; } = new("Test", "localhost");

        public TransportMessage? LastMessage { get; private set; }

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            LastMessage = message;
            return Task.FromResult(OperateResult.Success);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    // The listener is process-global and parallel tests' activities all land in `captured`, so the collection
    // must be thread-safe — a plain List.Add here races and can drop this test's own activity.
    private static ActivityListener _CreatePublishActivityListener(ConcurrentBag<Activity> captured)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source =>
                string.Equals(source.Name, MessagingDiagnostics.SourceName, StringComparison.Ordinal),
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = captured.Add,
        };

        ActivitySource.AddActivityListener(listener);

        return listener;
    }
}
