// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tests.Helpers;

namespace Tests.Internal;

public sealed class RouteByAffinityKeyTests : TestBase
{
    private const string _OrderUpdatedName = "orders.updated";

    [Fact]
    public async Task should_stamp_routing_affinity_key_from_route_by_selector_on_bus_and_queue_and_let_explicit_option_win()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderUpdated.Topic, MessageLanes.Both).RouteBy(static m => $"order:{m.OrderId}")
        );

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();

        var busPrepared = factory.Create(OrderUpdated.Topic, new OrderUpdated("42"), new PublishOptions());
        busPrepared.Message.Headers[Headers.RoutingAffinityKey].Should().Be("order:42");

        var queuePrepared = factory.Create(
            OrderUpdated.Topic,
            new OrderUpdated("42"),
            new QueueOptions(),
            lane: MessageLane.Queue
        );
        queuePrepared.Message.Headers[Headers.RoutingAffinityKey].Should().Be("order:42");

        var outboxPrepared = factory.Create(
            OrderUpdated.Topic,
            new OrderUpdated("42"),
            new OutboxOptions(),
            lane: MessageLane.Bus
        );
        outboxPrepared.Message.Headers[Headers.RoutingAffinityKey].Should().Be("order:42");

        // Explicit per-call RoutingAffinityKey takes precedence over RouteBy.
        var overridePrepared = factory.Create(
            OrderUpdated.Topic,
            new OrderUpdated("42"),
            new PublishOptions { RoutingAffinityKey = "override:99" }
        );
        overridePrepared.Message.Headers[Headers.RoutingAffinityKey].Should().Be("override:99");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_omit_routing_affinity_header_when_route_by_selector_returns_null_or_whitespace(string? key)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderUpdated.Topic, MessageLanes.Both).RouteBy(_ => key)
        );

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();
        var prepared = factory.Create(OrderUpdated.Topic, new OrderUpdated("42"), new PublishOptions());

        prepared.Message.Headers.Should().NotContainKey(Headers.RoutingAffinityKey);
    }

    [Fact]
    public async Task should_wrap_route_by_selector_exception_with_message_type()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
            messaging
                .Message(OrderUpdated.Topic, MessageLanes.Both)
                .RouteBy(static _ => throw new InvalidOperationException("boom"))
        );

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();
        var act = () => factory.Create(OrderUpdated.Topic, new OrderUpdated("42"), new PublishOptions());

        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*RouteBy selector failed*OrderUpdated*")
            .WithInnerException<InvalidOperationException>()
            .WithMessage("boom");
    }

    [Fact]
    public async Task should_validate_routing_affinity_key_derived_from_route_by()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        services.ConfigureMessaging(messaging =>
            messaging.Message(OrderUpdated.Topic, MessageLanes.Both).RouteBy(static m => $"order:\n{m.OrderId}")
        );

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var factory = provider.GetRequiredService<IMessagePublishRequestFactory>();
        var act = () => factory.Create(OrderUpdated.Topic, new OrderUpdated("42"), new PublishOptions());

        act.Should().Throw<InvalidOperationException>().WithMessage("*control characters*");
    }

    [Fact]
    public async Task should_merge_identical_route_by_declarations_and_reject_conflicting_ones()
    {
        // Identical shared declaration merges cleanly.
        var matching = new ServiceCollection();
        matching.AddLogging();
        matching.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        matching.ConfigureMessaging(_DeclareOrderUpdated);
        matching.ConfigureMessaging(_DeclareOrderUpdated);

        await using (var provider = matching.BuildServiceProvider())
        {
            await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
            var registry = provider.GetRequiredService<IMessageMetadataRegistry>();
            registry
                .TryGet(new MessageRouteKey(typeof(OrderUpdated), _OrderUpdatedName, MessageLane.Bus), out var meta)
                .Should()
                .BeTrue();
            meta!.RoutingAffinityKeySelector.Should().NotBeNull();
        }

        // Conflicting RouteBy declarations fail bootstrap.
        var conflicting = new ServiceCollection();
        conflicting.AddLogging();
        conflicting.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
        });
        conflicting.ConfigureMessaging(messaging =>
            messaging.Message(OrderUpdated.Topic, MessageLanes.Both).RouteBy(static m => $"a:{m.OrderId}")
        );
        conflicting.ConfigureMessaging(messaging =>
            messaging.Message(OrderUpdated.Topic, MessageLanes.Both).RouteBy(static m => $"b:{m.OrderId}")
        );

        await using var conflictingProvider = conflicting.BuildServiceProvider();
        var act = () => conflictingProvider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*route set*");
    }

    [Fact]
    public void should_reject_null_selector_and_late_route_by_configuration()
    {
        var services = new ServiceCollection();
        IMessageContractBuilder<OrderUpdated>? captured = null;

        services.ConfigureMessaging(messaging =>
        {
            captured = messaging.Message(OrderUpdated.Topic, MessageLanes.Both);
            var nullAct = () => captured.RouteBy(null!);
            nullAct.Should().Throw<ArgumentNullException>().WithParameterName("selector");
        });

        var lateAct = () => captured!.RouteBy(static m => m.OrderId);
        lateAct.Should().Throw<InvalidOperationException>().WithMessage("*ConfigureMessaging*");
    }

    [Fact]
    public void should_merge_routing_affinity_key_selector_with_last_override_in_metadata_registry()
    {
        Func<object, string?> first = static _ => "first";
        Func<object, string?> second = static _ => "second";

        var registry = new MessageMetadataRegistry([
            new MessageRegistration(
                typeof(OrderUpdated),
                MessageLane.Bus,
                _OrderUpdatedName,
                CorrelationSelector: null,
                new Dictionary<Type, object>(),
                [],
                RoutingAffinityKeySelector: first
            ),
            new MessageRegistration(
                typeof(OrderUpdated),
                MessageLane.Bus,
                _OrderUpdatedName,
                CorrelationSelector: null,
                new Dictionary<Type, object>(),
                [],
                RoutingAffinityKeySelector: null
            ),
            new MessageRegistration(
                typeof(OrderUpdated),
                MessageLane.Bus,
                _OrderUpdatedName,
                CorrelationSelector: null,
                new Dictionary<Type, object>(),
                [],
                RoutingAffinityKeySelector: second
            ),
        ]);

        registry
            .TryGet(new MessageRouteKey(typeof(OrderUpdated), _OrderUpdatedName, MessageLane.Bus), out var metadata)
            .Should()
            .BeTrue();
        metadata!.RoutingAffinityKeySelector.Should().BeSameAs(second);
    }

    [Fact]
    public async Task should_validate_named_transport_routing_affinity_key_against_named_transport_when_default_is_stricter()
    {
        // given: default transport enforces a strict 5-char ASCII mapping; named transport "partner" has no native limit
        const string partner = "partner";
        const string key = "order with spaces longer than 5";
        var partnerTransport = new RecordingQueueTransport();
        var strictMapping = new MessagingRoutingAffinityMapping(
            "x-default-group",
            maximumKeyLength: 5,
            printableAsciiOnly: true
        );
        await using var provider = _BuildNamedTransportProvider(
            partner,
            defaultRoutes: [new MessagingRoutingAffinityRoute(MessageLane.Queue, _OrderUpdatedName, strictMapping)],
            partnerRoutes: [],
            partnerTransport
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var partnerQueue = provider.GetRequiredKeyedService<IQueue>(partner);
        var monitoring = provider.GetRequiredService<IDataStorage>().GetMonitoringApi();

        // when: publishing directly and durably through the named transport with a key the default transport rejects
        await partnerQueue.EnqueueAsync(
            OrderUpdated.Topic,
            new OrderUpdated("42"),
            new QueueOptions { DeliveryMode = DeliveryMode.Direct, RoutingAffinityKey = key },
            AbortToken
        );
        var durableReceipt = await partnerQueue.EnqueueAsync(
            OrderUpdated.Topic,
            new OrderUpdated("43"),
            new QueueOptions { DeliveryMode = DeliveryMode.Durable, RoutingAffinityKey = key },
            AbortToken
        );
        var outboxReceipt = await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                (unit, cancellationToken) =>
                    unit.Outbox.EnqueueAsync(
                        CommittedTopic.FromRuntimeName<OrderUpdated>(_OrderUpdatedName),
                        new OrderUpdated("44"),
                        new OutboxOptions { TransportName = partner, RoutingAffinityKey = key },
                        cancellationToken
                    ),
                AbortToken
            );

        // then: the named transport gets all three with their key, the stored ones from the dispatcher
        await partnerTransport.WhenSentAsync(3, AbortToken);
        partnerTransport
            .Sent.Should()
            .HaveCount(3)
            .And.OnlyContain(message => message.Headers[Headers.RoutingAffinityKey] == key);

        durableReceipt.StorageId.Should().NotBeNull();
        (await monitoring.GetPublishedMessageAsync(durableReceipt.StorageId!.Value, AbortToken)).Should().NotBeNull();
        outboxReceipt.StorageId.Should().NotBeNull();
        (await monitoring.GetPublishedMessageAsync(outboxReceipt.StorageId!.Value, AbortToken)).Should().NotBeNull();
    }

    [Fact]
    public async Task should_reject_invalid_routing_affinity_key_for_named_transport_before_send_or_outbox_write()
    {
        // given: default transport has no native limit; named transport "partner" enforces a strict 5-char ASCII mapping
        const string partner = "partner";
        const string invalidKey = "too-long-key";
        var partnerTransport = new RecordingQueueTransport();
        var strictMapping = new MessagingRoutingAffinityMapping(
            "x-partner-group",
            maximumKeyLength: 5,
            printableAsciiOnly: true
        );
        await using var provider = _BuildNamedTransportProvider(
            partner,
            defaultRoutes: [],
            partnerRoutes: [new MessagingRoutingAffinityRoute(MessageLane.Queue, _OrderUpdatedName, strictMapping)],
            partnerTransport
        );
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var partnerQueue = provider.GetRequiredKeyedService<IQueue>(partner);
        var monitoring = provider.GetRequiredService<IDataStorage>().GetMonitoringApi();

        // when
        var directAct = () =>
            partnerQueue.EnqueueAsync(
                OrderUpdated.Topic,
                new OrderUpdated("42"),
                new QueueOptions { DeliveryMode = DeliveryMode.Direct, RoutingAffinityKey = invalidKey },
                AbortToken
            );
        var durableAct = () =>
            partnerQueue.EnqueueAsync(
                OrderUpdated.Topic,
                new OrderUpdated("43"),
                new QueueOptions { DeliveryMode = DeliveryMode.Durable, RoutingAffinityKey = invalidKey },
                AbortToken
            );

        // then: both direct and durable paths reject the key against the named transport before any send or write
        await directAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*x-partner-group*");
        await durableAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*x-partner-group*");
        partnerTransport.Sent.Should().BeEmpty();
        var stats = await monitoring.GetStatisticsAsync(AbortToken);
        stats.PublishedSucceeded.Should().Be(0);
        stats.PublishedFailed.Should().Be(0);
        stats.PublishedDelayed.Should().Be(0);
    }

    private static ServiceProvider _BuildNamedTransportProvider(
        string partnerName,
        IReadOnlyCollection<MessagingRoutingAffinityRoute> defaultRoutes,
        IReadOnlyCollection<MessagingRoutingAffinityRoute> partnerRoutes,
        RecordingQueueTransport partnerTransport
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseProcessLocalInMemoryStorage();
            setup.AddTransport(partnerName).UseInMemory();
        });
        services.ConfigureMessaging(messaging => messaging.Message(OrderUpdated.Topic, MessageLanes.Queue));
        TransportCapabilityOverrides.Replace(
            services,
            transportName: null,
            MessagingProviderCapabilities.Transport(
                "DefaultTest",
                [MessageLane.Bus, MessageLane.Queue],
                supportsIndependentLaneTopology: true,
                routingAffinityRoutes: defaultRoutes,
                supportsEveryInstance: true,
                supportsRequestReply: true
            )
        );
        TransportCapabilityOverrides.Replace(
            services,
            transportName: partnerName,
            MessagingProviderCapabilities.Transport(
                "PartnerTest",
                [MessageLane.Bus, MessageLane.Queue],
                supportsIndependentLaneTopology: true,
                routingAffinityRoutes: partnerRoutes,
                supportsEveryInstance: true
            )
        );
        services.AddKeyedSingleton<IQueueTransport>(partnerName, partnerTransport);
        return services.BuildServiceProvider();
    }

    // The dispatcher sends stored messages on its own thread, beside the test's direct send.
    private sealed class RecordingQueueTransport : IQueueTransport
    {
        private readonly ConcurrentQueue<TransportMessage> _sent = new();
        private readonly SemaphoreSlim _arrivals = new(0);

        public IReadOnlyCollection<TransportMessage> Sent => _sent;

        public BrokerAddress BrokerAddress => new("test", "partner");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default)
        {
            _sent.Enqueue(message);
            _arrivals.Release();
            return Task.FromResult(OperateResult.Success);
        }

        public async Task WhenSentAsync(int count, CancellationToken cancellationToken)
        {
            for (var i = 0; i < count; i++)
            {
                await _arrivals.WaitAsync(cancellationToken);
            }
        }

        public ValueTask DisposeAsync()
        {
            _arrivals.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static void _DeclareOrderUpdated(MessagingContributionBuilder messaging)
    {
        messaging.Message(OrderUpdated.Topic, MessageLanes.Both).RouteBy(static m => $"order:{m.OrderId}");
    }

    public sealed record OrderUpdated(string OrderId)
    {
        public static readonly SignalTopic<OrderUpdated> Topic = new("orders.updated");
    }
}
