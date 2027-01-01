// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

public sealed class ConsumerServiceSelectorTests
{
    [Fact]
    public void should_select_candidates_from_registry()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("test.messageName"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();

        // then
        candidates.Should().NotBeEmpty();
        candidates.Should().ContainSingle();

        var descriptor = candidates[0];
        descriptor.ConsumerType.Should().Be<SelectorTestConsumer>();
        descriptor.MethodName.Should().Be(nameof(IConsume<>.ConsumeAsync));
        descriptor.MessageName.Should().Be("test.messageName");
        // The binding is what a delivery runs through; a registered consumer without one could not be consumed.
        descriptor.MessageBinding.Should().BeSameAs(ConsumeMessageBinding.For<SelectorTestMessage>());
        descriptor.MessageType.Should().Be<SelectorTestMessage>();
    }

    [Fact]
    public void should_add_topic_name_prefix_when_configured()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("test.messageName"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
            messaging.Options.MessageNamePrefix = "my-app";
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();

        // then
        var descriptor = candidates[0];
        descriptor.MessageName.Should().Be("my-app.test.messageName");
    }

    [Fact]
    public void should_select_best_candidate_by_exact_match()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("orders.placed"), MessageLanes.Bus)
        );
        services.ConfigureMessaging(messaging => messaging.Message(AnotherSelectorTestMessage.Topic, MessageLanes.Bus));
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
            messaging.AddConsumer<AnotherSelectorConsumer>();
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();
        var best = selector.SelectBestCandidate("orders.placed", candidates);

        // then
        best.Should().NotBeNull();
        best.MessageName.Should().Be("orders.placed");
        best.ConsumerType.Should().Be<SelectorTestConsumer>();
    }

    [Fact]
    public void should_return_null_when_no_candidate_matches()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("orders.placed"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();
        var best = selector.SelectBestCandidate("non.existent.messageName", candidates);

        // then
        best.Should().BeNull();
    }

    [Fact]
    public void should_not_select_a_consumer_when_incoming_message_name_only_contains_registered_name_as_a_substring()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("orders.placed"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();
        var candidates = selector.SelectCandidates();

        // when
        var versioned = selector.SelectBestCandidate("orders.placed.v2", candidates);
        var prefixed = selector.SelectBestCandidate("legacy.orders.placed", candidates);
        var differentCase = selector.SelectBestCandidate("ORDERS.PLACED", candidates);

        // then
        versioned.Should().BeNull();
        prefixed.Should().BeNull();
        differentCase.Should().NotBeNull();
        differentCase.MessageName.Should().Be("orders.placed");
    }

    [Fact]
    public void should_handle_multiple_consumers_for_same_topic()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("orders.placed"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
            messaging.AddConsumer<SecondSelectorConsumer>();
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();

        // then
        candidates.Should().HaveCount(2);
        var ordersCandidates = candidates
            .Where(c => string.Equals(c.MessageName, "orders.placed", StringComparison.Ordinal))
            .ToList();
        ordersCandidates.Should().HaveCount(2);
    }

    [Fact]
    public void should_describe_the_consumed_message_type()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("test.messageName"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();
        var descriptor = candidates[0];

        // then
        descriptor.MessageType.Should().Be<SelectorTestMessage>();
    }

    [Fact]
    public void should_return_empty_when_no_registry()
    {
        // given - no registry registered
        var services = new ServiceCollection();
        services.AddLogging();
        services.Configure<MessagingOptions>(opt => { });
        services.TryAddSingleton<IConsumerServiceSelector, ConsumerServiceSelector>();

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();

        // then
        candidates.Should().BeEmpty();
    }

    [Fact]
    public void should_propagate_concurrency_setting()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("test.messageName"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
            messaging.Tune("tests.selector.primary", consumer => consumer.Concurrency(5));
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();

        // then
        candidates.Should().ContainSingle();
        candidates[0].Concurrency.Should().Be(5);
    }

    [Fact]
    public void should_default_concurrency_to_one()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.ConfigureMessaging(messaging =>
            messaging.Message(SignalTopic.FromRuntimeName<SelectorTestMessage>("test.messageName"), MessageLanes.Bus)
        );
        services.AddHeadlessMessaging(messaging =>
        {
            messaging.AddConsumer<SelectorTestConsumer>();
        });

        using var provider = services.BuildServiceProvider();
        var selector = provider.GetRequiredService<IConsumerServiceSelector>();

        // when
        var candidates = selector.SelectCandidates();

        // then
        candidates.Should().ContainSingle();
        candidates[0].Concurrency.Should().Be(1);
    }
}

// Test message and consumer
public sealed record SelectorTestMessage(string Id);

public sealed record AnotherSelectorTestMessage(string Id)
{
    public static readonly SignalTopic<AnotherSelectorTestMessage> Topic = new("orders.cancelled");
}

[BusConsumer("tests.selector.primary")]
public sealed class SelectorTestConsumer : IConsume<SelectorTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SelectorTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.selector.secondary")]
public sealed class SecondSelectorConsumer : IConsume<SelectorTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<SelectorTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}

[BusConsumer("tests.selector.another")]
public sealed class AnotherSelectorConsumer : IConsume<AnotherSelectorTestMessage>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<AnotherSelectorTestMessage> context,
        CancellationToken cancellationToken
    )
    {
        return ValueTask.FromResult(Result.Success);
    }
}
