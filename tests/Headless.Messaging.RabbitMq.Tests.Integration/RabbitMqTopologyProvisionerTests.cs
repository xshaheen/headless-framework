// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.RabbitMq;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Tests.Helpers;

namespace Tests;

/// <summary>
/// The shared topology as a deploy-time resource: setup creates what the registered consumers and Queue messages need,
/// the host only checks it, clear purges it, and teardown deletes it.
/// </summary>
[Collection<RabbitMqTopologyCollection>]
public sealed class RabbitMqTopologyProvisionerTests(RabbitMqFixture fixture) : TestBase
{
    [Fact]
    public async Task should_set_up_check_clear_and_tear_down_the_shared_topology()
    {
        // given
        var (provider, name, exchange) = _Build();
        await using var _ = provider;
        var queue = RabbitMqPhysicalAddress.Queue("", MessageLane.Queue, name, name);
        var topology = (await _ResourcesAsync(provider)).Should().ContainSingle(r => r.Kind == "RabbitMQ").Which;
        topology.Name.Should().Be("topology");

        // when
        await provider.ProvisionResourcesAsync(AbortToken);

        // then
        (await fixture.QueueExistsAsync(queue, AbortToken)).Should().BeTrue();
        (await fixture.QueueExistsAsync("headless_dlq." + queue, AbortToken)).Should().BeTrue();
        await topology.VerifyAsync(AbortToken);

        // and when — a message waits in the queue, then the state is cleared
        await _PublishAsync(exchange, name);
        (await _MessageCountAsync(queue)).Should().Be(1, "provision bound the queue to its routing key");
        await provider.PurgeResourcesAsync(AbortToken);

        // then
        (await _MessageCountAsync(queue)).Should().Be(0);

        // and when
        await provider.DeleteResourcesAsync(AbortToken);

        // then
        (await fixture.QueueExistsAsync(queue, AbortToken)).Should().BeFalse();
        (await fixture.QueueExistsAsync("headless_dlq." + queue, AbortToken)).Should().BeFalse();
        (await _ExchangeExistsAsync(RabbitMqPhysicalAddress.Exchange(exchange, MessageLane.Queue)))
            .Should()
            .BeTrue("the lane exchanges are shared by every service on the broker, so teardown keeps them");
        await FluentActions
            .Awaiting(() => topology.VerifyAsync(AbortToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*does not exist. Run 'resources provision'*");
    }

    [Fact]
    public async Task should_hold_readiness_and_recover_when_the_host_starts_before_resources_provision()
    {
        // given — a reachable broker without the topology is a deployment step not yet run, not an outage
        var (provider, name, exchange) = _Build();
        await using var _ = provider;
        var queue = RabbitMqPhysicalAddress.Queue("", MessageLane.Queue, name, name);

        // when, then
        await StartBeforeProvisioningScenario.RunAsync(
            provider,
            missing: "*RabbitMQ * does not exist. Run '",
            publishAsync: _ => _PublishAsync(exchange, name),
            received: () => provider.GetRequiredService<OrderConsumer>().Received.Task,
            AbortToken,
            beforeProvisioningAsync: async cancellationToken =>
                (await fixture.QueueExistsAsync(queue, cancellationToken))
                    .Should()
                    .BeFalse("the host only checks the topology; the deployment creates it"),
            // The one run of the scenario on the 30-second check an application has: the others run it every second.
            keepHostCheckInterval: true
        );
    }

    [Fact]
    public async Task should_hold_readiness_and_recover_an_every_instance_consumer_when_the_lane_exchange_is_missing()
    {
        // given — an every-instance consumer declares its own queue at subscribe, but binds it to the shared Bus exchange
        // only the deployment creates
        var (provider, name, exchange) = _Build(lane: MessageLane.Bus);
        await using var _ = provider;
        var consumer = provider.GetRequiredService<OrderConsumer>();

        // when, then
        await StartBeforeProvisioningScenario.RunAsync(
            provider,
            missing: "*RabbitMQ * does not exist. Run '",
            // An every-instance queue holds only what arrives after its binding, so publish once the rebuilt
            // subscription reports itself established.
            publishAsync: async cancellationToken =>
            {
                await consumer
                    .Established.Task.WaitAsync(StartBeforeProvisioningScenario.RecoveryWindow, cancellationToken)
                    .ConfigureAwait(false);
                await _PublishAsync(exchange, name, MessageLane.Bus);
            },
            received: () => consumer.Received.Task,
            AbortToken,
            beforeProvisioningAsync: async _ =>
                (await _ExchangeExistsAsync(RabbitMqPhysicalAddress.Exchange(exchange, MessageLane.Bus)))
                    .Should()
                    .BeFalse("the host only checks the topology; the deployment creates it")
        );
    }

    [Fact]
    public async Task should_hold_the_resources_warmup_naming_the_missing_queue_until_resources_provision_runs()
    {
        // given
        var (provider, name, exchange) = _Build();
        await using var _ = provider;
        var queue = RabbitMqPhysicalAddress.Queue("", MessageLane.Queue, name, name);
        var warmup = provider.GetServices<IWarmup>().Should().ContainSingle(w => w.Name == "Resources").Which;

        // The lane exchanges exist, as another service's setup leaves them, so the queue is what is missing.
        var connection = await fixture.GetConnectionAsync();
        await using (var channel = await connection.CreateChannelAsync(cancellationToken: AbortToken))
        {
            foreach (var lane in new[] { MessageLane.Bus, MessageLane.Queue })
            {
                await RabbitMqQueueTopology.EnsureExchangeAsync(
                    channel,
                    RabbitMqPhysicalAddress.Exchange(exchange, lane),
                    RabbitMqPhysicalAddress.ExchangeType(lane),
                    AbortToken
                );
            }
        }

        // when
        var beforeSetup = () => warmup.WarmUpAsync(AbortToken);

        // then
        await beforeSetup
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*RabbitMQ queue '{queue}' does not exist. Run 'resources provision'*");

        // and when - the deployment creates the topology
        await provider.ProvisionResourcesAsync(AbortToken);

        // then
        await warmup.WarmUpAsync(AbortToken);
    }

    [Fact]
    public async Task should_consume_once_the_deployment_set_the_topology_up()
    {
        // given
        var (provider, name, exchange) = _Build();
        await using var _ = provider;
        await provider.ProvisionResourcesAsync(AbortToken);

        // when
        await provider.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await _PublishAsync(exchange, name);

        // then
        await provider
            .GetRequiredService<OrderConsumer>()
            .Received.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
    }

    [Fact]
    public async Task should_keep_another_services_queue_and_bindings_when_one_host_tears_down()
    {
        // The second live queue would have the same name as the first dead-letter queue under suffix naming.
        var (first, firstName, exchange) = _Build();
        await using var _ = first;
        var (second, secondName, _) = _Build(firstName + ".dlq", exchange);
        await using var __ = second;
        await first.ProvisionResourcesAsync(AbortToken);
        await second.ProvisionResourcesAsync(AbortToken);
        var secondQueue = RabbitMqPhysicalAddress.Queue("", MessageLane.Queue, secondName, secondName);

        // when
        await first.DeleteResourcesAsync(AbortToken);

        // then — the first service's queues are gone; the shared exchanges, including the Bus lane's that nothing
        // binds here but every host requires, and the second service's binding stay
        (
            await fixture.QueueExistsAsync(
                RabbitMqPhysicalAddress.Queue("", MessageLane.Queue, firstName, firstName),
                AbortToken
            )
        )
            .Should()
            .BeFalse();
        (await _ExchangeExistsAsync(RabbitMqPhysicalAddress.Exchange(exchange, MessageLane.Queue))).Should().BeTrue();
        (
            await _ExchangeExistsAsync(
                RabbitMqQueueTopology.DeadLetterExchange(RabbitMqPhysicalAddress.Exchange(exchange, MessageLane.Queue))
            )
        )
            .Should()
            .BeTrue();
        (await _ExchangeExistsAsync(RabbitMqPhysicalAddress.Exchange(exchange, MessageLane.Bus))).Should().BeTrue();
        await (await _ResourcesAsync(second))
            .Single(r => string.Equals(r.Kind, "RabbitMQ", StringComparison.Ordinal))
            .VerifyAsync(AbortToken);
        await _PublishAsync(exchange, secondName);
        (await _MessageCountAsync(secondQueue)).Should().Be(1, "the second service's binding survived the teardown");

        // and the second service still starts against the remaining topology and consumes what was published
        await second.GetRequiredService<IBootstrapper>().BootstrapAsync(AbortToken);
        await second.GetRequiredService<OrderConsumer>().Received.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);

        // and when — the last service tears down
        await second.DeleteResourcesAsync(AbortToken);

        // then — its queue goes; the shared exchanges stay
        (await fixture.QueueExistsAsync(secondQueue, AbortToken)).Should().BeFalse();
        (await _ExchangeExistsAsync(RabbitMqPhysicalAddress.Exchange(exchange, MessageLane.Queue))).Should().BeTrue();
    }

    [Fact]
    public async Task should_leave_a_queue_this_host_only_publishes_to_untouched_by_clear_and_teardown()
    {
        // given — the consumer service owns the queue; the publisher only sends to it
        var (consumer, name, exchange) = _Build();
        await using var _ = consumer;
        var (publisher, _, _) = _Build(name, exchange, consume: false);
        await using var __ = publisher;
        var queue = RabbitMqPhysicalAddress.Queue("", MessageLane.Queue, name, name);
        await consumer.ProvisionResourcesAsync(AbortToken);
        await publisher.ProvisionResourcesAsync(AbortToken);
        await _PublishAsync(exchange, name);

        // when
        await publisher.PurgeResourcesAsync(AbortToken);
        await publisher.DeleteResourcesAsync(AbortToken);

        // then
        (await fixture.QueueExistsAsync("headless_dlq." + queue, AbortToken)).Should().BeTrue();
        (await _MessageCountAsync(queue))
            .Should()
            .Be(1, "the publisher neither purged nor deleted the consumer's queue");
        (await _ExchangeExistsAsync(RabbitMqPhysicalAddress.Exchange(exchange, MessageLane.Queue))).Should().BeTrue();
    }

    [Fact]
    public async Task should_declare_the_queue_when_the_message_lifetime_is_the_longest_the_options_allow()
    {
        // given — 3650 days in milliseconds needs a 64-bit queue argument
        var (provider, name, exchange) = _Build(messageLifetime: TimeSpan.FromDays(3650));
        await using var _ = provider;
        var queue = RabbitMqPhysicalAddress.Queue("", MessageLane.Queue, name, name);

        // when
        await provider.ProvisionResourcesAsync(AbortToken);
        await _PublishAsync(exchange, name);

        // then
        (await _MessageCountAsync(queue)).Should().Be(1);
        await provider.DeleteResourcesAsync(AbortToken);
    }

    private (ServiceProvider Provider, string Name, string Exchange) _Build(
        string? name = null,
        string? exchange = null,
        bool consume = true,
        MessageLane lane = MessageLane.Queue,
        TimeSpan? messageLifetime = null
    )
    {
        name ??= $"topology-{Guid.NewGuid():N}";
        exchange ??= $"topology-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<OrderConsumer>();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseRabbitMq(options =>
            {
                options.HostName = fixture.HostName;
                options.VirtualHost = fixture.VirtualHost;
                options.Port = fixture.Port;
                options.UserName = fixture.UserName;
                options.Password = fixture.Password;
                options.ExchangeName = exchange;
                options.QueueArguments.EnableDeadLettering = true;
                options.QueueArguments.MessageLifetime = messageLifetime ?? options.QueueArguments.MessageLifetime;
            });
            setup.UseInMemoryStorage();
            setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        });
        services.ConfigureMessaging(messaging =>
        {
            if (lane is MessageLane.Bus)
            {
                messaging
                    .Message(SignalTopic.FromRuntimeName<Order>(name), MessageLanes.Bus, "1")
                    .OnBus(bus => bus.RawPayload());
                messaging.AddModule<CacheModule>();
            }
            else
            {
                messaging
                    .Message(SignalTopic.FromRuntimeName<Order>(name), MessageLanes.Queue, "1")
                    .OnQueue(queue => queue.RawPayload());

                if (consume)
                {
                    messaging.AddModule<OrderModule>();
                }
            }
        });

        return (services.BuildServiceProvider(), name, exchange);
    }

    private static async Task<List<IResourceProvisioner>> _ResourcesAsync(IServiceProvider provider)
    {
        var resources = new List<IResourceProvisioner>();

        foreach (var source in provider.GetServices<IResourceProvisionerSource>())
        {
            resources.AddRange(await source.GetProvisionersAsync(AbortToken));
        }

        return resources;
    }

    private async Task _PublishAsync(string exchange, string name, MessageLane lane = MessageLane.Queue)
    {
        var connection = await fixture.GetConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: AbortToken);
        var properties = new BasicProperties
        {
            ContentType = "application/json",
            Persistent = true,
            MessageId = $"producer-{Guid.NewGuid():N}",
        };

        await channel.BasicPublishAsync(
            RabbitMqPhysicalAddress.Exchange(exchange, lane),
            RabbitMqPhysicalAddress.RoutingKey(lane, name),
            mandatory: true,
            properties,
            // Names match the contract: Order's constructor parameter is required, so a body without "Value" is poison.
            """{"Value":"first"}"""u8.ToArray(),
            AbortToken
        );
    }

    private async Task<uint> _MessageCountAsync(string queue)
    {
        var connection = await fixture.GetConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: AbortToken);

        return (await channel.QueueDeclarePassiveAsync(queue, AbortToken)).MessageCount;
    }

    private async Task<bool> _ExchangeExistsAsync(string exchange)
    {
        var connection = await fixture.GetConnectionAsync();
        await using var channel = await connection.CreateChannelAsync(cancellationToken: AbortToken);

        try
        {
            await channel.ExchangeDeclarePassiveAsync(exchange, AbortToken);

            return true;
        }
        catch (OperationInterruptedException e) when (e.ShutdownReason?.ReplyCode == Constants.NotFound)
        {
            return false;
        }
    }

    public sealed record Order(string Value);

    public sealed class OrderModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddQueueConsumer<OrderConsumer, Order>(
                "tests.rabbitmq.topology",
                TestConsumerDispatch.FromServices<OrderConsumer, Order>()
            );
    }

    public sealed class CacheModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog) =>
            catalog.AddBusConsumer<OrderConsumer, Order>(
                "tests.rabbitmq.topology.cache",
                everyInstance: true,
                TestConsumerDispatch.FromServices<OrderConsumer, Order>(),
                onSubscriptionEstablished: static (services, _, _) =>
                {
                    services.GetRequiredService<OrderConsumer>().Established.TrySetResult();

                    return ValueTask.CompletedTask;
                }
            );
    }

    public sealed class OrderConsumer : IConsume<Order>
    {
        public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Established { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<Result> ConsumeAsync(ConsumeContext<Order> context, CancellationToken cancellationToken)
        {
            Received.TrySetResult();

            return ValueTask.FromResult(Result.Success);
        }
    }
}
