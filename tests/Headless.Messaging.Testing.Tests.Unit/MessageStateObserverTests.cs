// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Testing;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class MessageStateObserverTests : TestBase
{
    [Fact]
    public async Task should_observe_outbox_and_inbox_settlement_without_messaging_test_harness()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
            messaging.AddModule<OrderCreatedModule>();
        });
        services.AddMessagingStateObserver();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var observer = provider.GetRequiredService<MessageStateObserver>();
        var bus = provider.GetRequiredService<IBus>();

        // when
        await bus.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-OBS-1", 19.99m),
            cancellationToken: AbortToken
        );
        var outbox = await observer.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            cancellationToken: AbortToken
        );
        var inbox = await observer.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            e => string.Equals(e.OrderId, "ORD-OBS-1", StringComparison.Ordinal),
            cancellationToken: AbortToken
        );

        // then
        outbox.Direction.Should().Be(MessageType.Publish);
        outbox.Status.Should().Be(StatusName.Succeeded);
        outbox.IsTerminal.Should().BeTrue();
        inbox.Direction.Should().Be(MessageType.Subscribe);
        inbox.Status.Should().Be(StatusName.Succeeded);
        inbox.IsTerminal.Should().BeTrue();
        observer.OutboxTransitions.Should().Contain(outbox);
        observer.InboxTransitions.Should().Contain(inbox);

        // Predicate and lane overloads also match the already-recorded transitions.
        var outboxByPredicate = await observer.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            e => string.Equals(e.OrderId, "ORD-OBS-1", StringComparison.Ordinal),
            cancellationToken: AbortToken
        );
        var outboxByLane = await observer.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            MessageLane.Bus,
            cancellationToken: AbortToken
        );
        var inboxByDefault = await observer.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            cancellationToken: AbortToken
        );
        var inboxByLane = await observer.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            MessageLane.Bus,
            cancellationToken: AbortToken
        );
        var inboxStatus = await observer.WaitForInboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            cancellationToken: AbortToken
        );
        var inboxStatusByLane = await observer.WaitForInboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            MessageLane.Bus,
            cancellationToken: AbortToken
        );
        var inboxByConsumer = await observer.WaitForInboxCommittedAsync<OrderCreatedEvent>(
            consumerIdentity: OrderCreatedModule.Identity,
            cancellationToken: AbortToken
        );

        outboxByPredicate.StorageId.Should().Be(outbox.StorageId);
        outboxByLane.StorageId.Should().Be(outbox.StorageId);
        inboxByDefault.StorageId.Should().Be(inbox.StorageId);
        inboxByLane.StorageId.Should().Be(inbox.StorageId);
        inboxStatus.StorageId.Should().Be(inbox.StorageId);
        inboxStatusByLane.StorageId.Should().Be(inbox.StorageId);
        inboxByConsumer.Should().BeSameAs(inbox);
    }

    [Fact]
    public async Task should_work_with_a_non_in_memory_transport_without_replacing_it()
    {
        // given: a custom non-in-memory bus transport (where AddMessagingTestHarness would throw)
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.RegisterExtension(new FakeBrokerTransportExtension());
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
        });
        services.AddMessagingStateObserver();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var observer = provider.GetRequiredService<MessageStateObserver>();
        var bus = provider.GetRequiredService<IBus>();

        // when
        await bus.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-BROKER-1", 55m),
            cancellationToken: AbortToken
        );
        var outbox = await observer.WaitForOutboxStatusAsync<OrderCreatedEvent>(
            StatusName.Succeeded,
            cancellationToken: AbortToken
        );

        // then
        outbox.Status.Should().Be(StatusName.Succeeded);
        outbox.Message.Should().BeOfType<OrderCreatedEvent>().Which.OrderId.Should().Be("ORD-BROKER-1");
        provider.GetRequiredService<IBusTransport>().Should().BeOfType<FakeBrokerBusTransport>();
    }

    [Fact]
    public void should_register_idempotently()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
        });

        // when
        services.AddMessagingStateObserver().AddMessagingStateObserver();
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetRequiredService<MessageStateObserver>().Should().NotBeNull();
        provider.GetServices<IMessageStateObserver>().Should().ContainSingle();
    }

    [Fact]
    public async Task should_clear_recorded_transitions_and_time_out_with_diagnostic_exception()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(OrderCreatedEvent.Topic, MessageLanes.Bus);
        });
        services.AddMessagingStateObserver();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);

        var observer = provider.GetRequiredService<MessageStateObserver>();
        var bus = provider.GetRequiredService<IBus>();

        await bus.PublishAsync(
            OrderCreatedEvent.Topic,
            new OrderCreatedEvent("ORD-CLR-1", 10m),
            cancellationToken: AbortToken
        );
        await observer.WaitForOutboxStatusAsync<OrderCreatedEvent>(StatusName.Succeeded, cancellationToken: AbortToken);
        observer.OutboxTransitions.Should().NotBeEmpty();

        // when
        observer.Clear();

        // then
        observer.OutboxTransitions.Should().BeEmpty();
        observer.InboxTransitions.Should().BeEmpty();

        var act = () =>
            observer.WaitForOutboxStatusAsync<OrderCreatedEvent>(
                StatusName.Succeeded,
                timeout: TimeSpan.FromMilliseconds(20),
                cancellationToken: AbortToken
            );
        await act.Should().ThrowAsync<MessageObservationTimeoutException>();
    }

    private sealed class FakeBrokerTransportExtension : IMessagesOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddMessagingProviderCapabilities(
                MessagingProviderCapabilities.Transport(
                    "FakeBroker",
                    [MessageLane.Bus],
                    supportsIndependentLaneTopology: false
                )
            );
            services.AddSingleton<IBusTransport, FakeBrokerBusTransport>();
            services.AddSingleton<ITransport>(sp => sp.GetRequiredService<IBusTransport>());
            services.AddSingleton(Substitute.For<IConsumerClientFactory>());
        }
    }

    private sealed class FakeBrokerBusTransport : IBusTransport
    {
        public BrokerAddress BrokerAddress => new("fake-broker", "localhost:9999");

        public Task<OperateResult> SendAsync(TransportMessage message, CancellationToken cancellationToken = default) =>
            Task.FromResult(OperateResult.Success);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
