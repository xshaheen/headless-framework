// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class MethodMatcherCacheInboxTests : TestBase
{
    private const string _ConsumerIdentity = "consumer";

    [Theory]
    [InlineData("orders.created", "consumer", "1", MessageLane.Bus)]
    [InlineData("preorders", "consumer", "1", MessageLane.Bus)]
    [InlineData("Orders", "consumer", "1", MessageLane.Bus)]
    [InlineData("orders", "other-consumer", "1", MessageLane.Bus)]
    [InlineData("orders", "Consumer", "1", MessageLane.Bus)]
    [InlineData("orders", "consumer", "2", MessageLane.Bus)]
    [InlineData("orders", "consumer", "1", MessageLane.Queue)]
    public void should_reject_inbox_when_any_persisted_identity_component_differs(
        string contract,
        string consumer,
        string version,
        MessageLane lane
    )
    {
        using var provider = _CreateProvider(MessageLane.Bus);
        var cache = provider.GetRequiredService<MethodMatcherCache>();

        cache.TryGetInboxExecutor(consumer, contract, version, lane, out var descriptor).Should().BeFalse();
        descriptor.Should().BeNull();
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public void should_resolve_exact_inbox_identity_to_current_group(MessageLane lane)
    {
        using var provider = _CreateProvider(lane);
        var cache = provider.GetRequiredService<MethodMatcherCache>();

        cache.TryGetInboxExecutor("consumer", "orders", "1", lane, out var descriptor).Should().BeTrue();
        descriptor.Should().NotBeNull();
        // A declared Bus consumer subscribes under its identity; a Queue consumer under its message name.
        descriptor.SubscriptionName.Should().Be(lane is MessageLane.Bus ? _ConsumerIdentity : "orders");
        descriptor.Lane.Should().Be(lane);
    }

    [Theory]
    [InlineData(MessageLane.Bus, "orders.*")]
    [InlineData(MessageLane.Bus, "orders.#")]
    [InlineData(MessageLane.Queue, "orders.*")]
    [InlineData(MessageLane.Queue, "orders.#")]
    public void should_reject_wildcards_in_public_inbox_contract_registrations(MessageLane lane, string contract)
    {
        var act = () =>
        {
            using var provider = _CreateProvider(lane, contract);
            provider.GetRequiredService<IConsumerServiceSelector>().SelectCandidates();
        };

        act.Should().Throw<ArgumentException>().WithMessage("*contains invalid character*");
    }

    private static ServiceProvider _CreateProvider(MessageLane lane, string contract = "orders")
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>(contract), MessageLanes.Both)
        );
        services.AddHeadlessMessaging(setup =>
        {
            if (lane is MessageLane.Bus)
            {
                setup.AddConsumer<BusInboxConsumer>();
            }
            else
            {
                setup.AddConsumer<QueueInboxConsumer>();
            }
        });
        return services.BuildServiceProvider();
    }

    [BusConsumer(_ConsumerIdentity)]
    private sealed class BusInboxConsumer : IConsume<SelectorTestMessage>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<SelectorTestMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }

    [QueueConsumer(_ConsumerIdentity)]
    private sealed class QueueInboxConsumer : IConsume<SelectorTestMessage>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<SelectorTestMessage> context,
            CancellationToken cancellationToken
        ) => ValueTask.FromResult(Result.Success);
    }
}
