// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests.Configuration;

public sealed class DefaultDeliveryModeTests : TestBase
{
    [Theory]
    [InlineData(MessageLane.Bus, DeliveryMode.Durable)]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable)]
    [InlineData(MessageLane.Bus, DeliveryMode.Direct)]
    [InlineData(MessageLane.Queue, DeliveryMode.Direct)]
    public async Task should_inherit_global_mode_in_all_ordinary_call_forms(MessageLane lane, DeliveryMode mode)
    {
        await using var provider = _CreateProvider(mode);
        await using var scope = provider.CreateAsyncScope();
        provider.GetRequiredService<IOptions<MessagingOptions>>().Value.DefaultDeliveryMode.Should().Be(mode);
        var message = new TestMessage("inherit");
        if (lane == MessageLane.Bus)
        {
            var bus = scope.ServiceProvider.GetRequiredService<IBus>();
            await bus.PublishAsync(TestMessage.Topic, message, AbortToken);
            await bus.PublishAsync(TestMessage.Topic, message, options: null, AbortToken);
            await bus.PublishAsync(
                TestMessage.Topic,
                message,
                new PublishOptions { CorrelationId = "record" },
                AbortToken
            );
            await bus.PublishAsync(
                TestMessage.Topic,
                message,
                static options => options.WithCorrelationId("fluent"),
                AbortToken
            );
        }
        else
        {
            var queue = scope.ServiceProvider.GetRequiredService<IQueue>();
            await queue.EnqueueAsync(TestMessage.Topic, message, AbortToken);
            await queue.EnqueueAsync(TestMessage.Topic, message, options: null, AbortToken);
            await queue.EnqueueAsync(
                TestMessage.Topic,
                message,
                new QueueOptions { CorrelationId = "record" },
                AbortToken
            );
            await queue.EnqueueAsync(
                TestMessage.Topic,
                message,
                static options => options.WithCorrelationId("fluent"),
                AbortToken
            );
        }

        await _AssertStoredCountAsync(provider, lane, mode == DeliveryMode.Durable ? 4 : 0);
    }

    [Theory]
    [InlineData(MessageLane.Bus, DeliveryMode.Durable, DeliveryMode.Direct)]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable, DeliveryMode.Direct)]
    [InlineData(MessageLane.Bus, DeliveryMode.Direct, DeliveryMode.Durable)]
    [InlineData(MessageLane.Queue, DeliveryMode.Direct, DeliveryMode.Durable)]
    public async Task should_prioritize_explicit_mode_over_global_mode(
        MessageLane lane,
        DeliveryMode globalMode,
        DeliveryMode explicitMode
    )
    {
        await using var provider = _CreateProvider(globalMode);
        await using var scope = provider.CreateAsyncScope();
        var message = new TestMessage("override");
        if (lane == MessageLane.Bus)
        {
            await scope
                .ServiceProvider.GetRequiredService<IBus>()
                .PublishAsync(
                    TestMessage.Topic,
                    message,
                    new PublishOptions { DeliveryMode = explicitMode },
                    AbortToken
                );
        }
        else
        {
            await scope
                .ServiceProvider.GetRequiredService<IQueue>()
                .EnqueueAsync(TestMessage.Topic, message, new QueueOptions { DeliveryMode = explicitMode }, AbortToken);
        }

        await _AssertStoredCountAsync(provider, lane, explicitMode == DeliveryMode.Durable ? 1 : 0);
    }

    [Fact]
    public async Task should_reject_invalid_global_mode_through_options_validation()
    {
        await using var provider = _CreateProvider((DeliveryMode)99);

        var resolve = () => provider.GetRequiredService<IOptions<MessagingOptions>>().Value;

        resolve.Should().Throw<OptionsValidationException>().WithMessage("*Default Delivery Mode*");
    }

    [Theory]
    [InlineData(MessageLane.Bus, DeliveryMode.Durable, DeliveryMode.Direct)]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable, DeliveryMode.Direct)]
    [InlineData(MessageLane.Bus, DeliveryMode.Direct, DeliveryMode.Durable)]
    [InlineData(MessageLane.Queue, DeliveryMode.Direct, DeliveryMode.Durable)]
    public async Task should_prioritize_type_policy_over_global_mode(
        MessageLane lane,
        DeliveryMode globalMode,
        DeliveryMode typeMode
    )
    {
        await using var provider = _CreateProvider(globalMode, contract =>
            contract.OnBus(route => route.WithDeliveryMode(typeMode)).OnQueue(route => route.WithDeliveryMode(typeMode))
        );

        await _PublishAsync(provider, lane, new TestMessage("type-policy"), explicitMode: null);

        await _AssertStoredCountAsync(provider, lane, typeMode == DeliveryMode.Durable ? 1 : 0);
    }

    [Theory]
    [InlineData(MessageLane.Bus, DeliveryMode.Durable, DeliveryMode.Direct)]
    [InlineData(MessageLane.Queue, DeliveryMode.Durable, DeliveryMode.Direct)]
    [InlineData(MessageLane.Bus, DeliveryMode.Direct, DeliveryMode.Durable)]
    [InlineData(MessageLane.Queue, DeliveryMode.Direct, DeliveryMode.Durable)]
    public async Task should_prioritize_explicit_mode_over_type_policy(
        MessageLane lane,
        DeliveryMode typeMode,
        DeliveryMode explicitMode
    )
    {
        // The host default agrees with the type policy so only the per-call override can produce the outcome.
        await using var provider = _CreateProvider(typeMode, contract =>
            contract.OnBus(route => route.WithDeliveryMode(typeMode)).OnQueue(route => route.WithDeliveryMode(typeMode))
        );

        await _PublishAsync(provider, lane, new TestMessage("explicit"), explicitMode);

        await _AssertStoredCountAsync(provider, lane, explicitMode == DeliveryMode.Durable ? 1 : 0);
    }

    [Fact]
    public async Task should_resolve_type_policy_per_lane()
    {
        await using var provider = _CreateProvider(DeliveryMode.Durable, contract =>
            contract
                .OnBus(route => route.WithDeliveryMode(DeliveryMode.Direct))
                .OnQueue(route => route.WithDeliveryMode(DeliveryMode.Durable))
        );

        await _PublishAsync(provider, MessageLane.Bus, new TestMessage("bus"), explicitMode: null);
        await _PublishAsync(provider, MessageLane.Queue, new TestMessage("queue"), explicitMode: null);

        await _AssertStoredCountAsync(provider, MessageLane.Bus, 0);
        await _AssertStoredCountAsync(provider, MessageLane.Queue, 1);
    }

    [Theory]
    [InlineData(MessageLane.Bus)]
    [InlineData(MessageLane.Queue)]
    public async Task should_reject_a_delay_on_a_type_registered_direct_before_any_effect(MessageLane lane)
    {
        await using var provider = _CreateProvider(DeliveryMode.Durable, contract =>
            contract
                .OnBus(route => route.WithDeliveryMode(DeliveryMode.Direct))
                .OnQueue(route => route.WithDeliveryMode(DeliveryMode.Direct))
        );
        var message = new TestMessage("delayed");
        var delay = TimeSpan.FromMinutes(1);

        await using var scope = provider.CreateAsyncScope();
        var act = () =>
            lane == MessageLane.Bus
                ? scope
                    .ServiceProvider.GetRequiredService<IBus>()
                    .PublishAsync(TestMessage.Topic, message, new PublishOptions { Delay = delay }, AbortToken)
                : scope
                    .ServiceProvider.GetRequiredService<IQueue>()
                    .EnqueueAsync(TestMessage.Topic, message, new QueueOptions { Delay = delay }, AbortToken);

        await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*Direct delivery cannot specify a delay*");
        await _AssertStoredCountAsync(provider, lane, 0);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(3)]
    public void should_reject_an_undefined_type_policy_at_registration(int mode)
    {
        var act = () =>
            new ServiceCollection().ConfigureMessaging(messaging =>
                messaging
                    .Message(TestMessage.Topic, MessageLanes.Bus)
                    .OnBus(route => route.WithDeliveryMode((DeliveryMode)mode))
            );

        act.Should().Throw<ArgumentException>().WithMessage("*mode*");
    }

    private static async Task _PublishAsync(
        IServiceProvider provider,
        MessageLane lane,
        TestMessage message,
        DeliveryMode? explicitMode
    )
    {
        await using var scope = provider.CreateAsyncScope();

        if (lane == MessageLane.Bus)
        {
            await scope
                .ServiceProvider.GetRequiredService<IBus>()
                .PublishAsync(
                    TestMessage.Topic,
                    message,
                    new PublishOptions { DeliveryMode = explicitMode },
                    AbortToken
                );
        }
        else
        {
            await scope
                .ServiceProvider.GetRequiredService<IQueue>()
                .EnqueueAsync(TestMessage.Topic, message, new QueueOptions { DeliveryMode = explicitMode }, AbortToken);
        }
    }

    private static ServiceProvider _CreateProvider(
        DeliveryMode mode,
        Action<IMessageContractBuilder<TestMessage>>? contract = null
    )
    {
        var services = new ServiceCollection();
        services.ConfigureMessaging(messaging =>
        {
            var declared = messaging.Message(TestMessage.Topic, MessageLanes.Both);
            contract?.Invoke(declared);
        });

        return _CreateProvider(services, mode, registrations: null);
    }

    private static ServiceProvider _CreateProvider(
        ServiceCollection services,
        DeliveryMode mode,
        Action<MessagingSetupBuilder>? registrations
    )
    {
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
            setup.Options.DefaultDeliveryMode = mode;
            registrations?.Invoke(setup);
        });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task _AssertStoredCountAsync(IServiceProvider provider, MessageLane lane, int expected)
    {
        var messages = await provider
            .GetRequiredService<IDataStorage>()
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Lane = lane,
                    PageSize = 10,
                },
                AbortToken
            );
        messages.TotalItems.Should().Be(expected);
    }

    private sealed record TestMessage(string Value)
    {
        public static readonly SignalTopic<TestMessage> Topic = new("test.default-mode");
    }
}
