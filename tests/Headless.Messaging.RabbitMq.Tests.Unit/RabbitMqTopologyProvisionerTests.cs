// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.RabbitMq;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Tests;

public sealed class RabbitMqTopologyProvisionerTests : TestBase
{
    [Fact]
    public void should_report_the_public_kind_constant()
    {
        // given
        var provisioner = new RabbitMqTopologyProvisioner(
            Substitute.For<IConnectionChannelPool>(),
            Options.Create(
                new RabbitMqMessagingOptions
                {
                    HostName = "localhost",
                    UserName = "test_user",
                    Password = "test_pass",
                }
            )
        );

        // when
        var kind = provisioner.Kind;

        // then
        // The value is what an operator passes to 'resources provision -k', so the constant must not change it.
        kind.Should().Be(SetupMessagingRabbitMq.TopologyResourceKind).And.Be("RabbitMQ");
    }

    [Fact]
    public void should_own_only_the_queues_this_host_consumes()
    {
        // given — the host consumes "orders" and only publishes "invoices"
        var topology = new MessagingTopology(
            [new TopologySubscription("orders", MessageLane.Queue, ConsumerSubscriptionKind.Competing, ["orders"])],
            [new TopologyMessage("orders", MessageLane.Queue), new TopologyMessage("invoices", MessageLane.Queue)]
        );

        // when
        var queues = RabbitMqTopologyProvisioner.Queues(topology);

        // then
        queues.Should().HaveCount(2);
        queues.Should().ContainSingle(q => q.Name == "queue.orders").Which.Owned.Should().BeTrue();
        queues.Should().ContainSingle(q => q.Name == "queue.invoices").Which.Owned.Should().BeFalse();
    }

    [Fact]
    public void should_own_a_bus_identity_queue_and_skip_every_instance_subscriptions()
    {
        // given
        var topology = new MessagingTopology(
            [
                new TopologySubscription("billing", MessageLane.Bus, ConsumerSubscriptionKind.Competing, ["paid"]),
                new TopologySubscription("cache", MessageLane.Bus, ConsumerSubscriptionKind.EveryInstance, ["paid"]),
            ],
            [new TopologyMessage("paid", MessageLane.Bus)]
        );

        // when
        var queues = RabbitMqTopologyProvisioner.Queues(topology);

        // then
        queues.Should().ContainSingle().Which.Owned.Should().BeTrue();
    }

    [Fact]
    public void should_mark_only_a_sequential_competing_queue_for_a_single_active_consumer()
    {
        // given
        var topology = new MessagingTopology(
            [
                new TopologySubscription("orders", MessageLane.Queue, ConsumerSubscriptionKind.Competing, ["orders"])
                {
                    SingleActiveConsumer = true,
                },
                new TopologySubscription("billing", MessageLane.Bus, ConsumerSubscriptionKind.Competing, ["paid"]),
            ],
            // The host also publishes the message it consumes sequentially: the two entries name one queue.
            [new TopologyMessage("orders", MessageLane.Queue), new TopologyMessage("paid", MessageLane.Bus)]
        );

        // when
        var queues = RabbitMqTopologyProvisioner.Queues(topology);

        // then
        queues.Should().ContainSingle(q => q.Name == "queue.orders").Which.SingleActiveConsumer.Should().BeTrue();
        queues.Should().ContainSingle(q => q.Name == "bus.billing").Which.SingleActiveConsumer.Should().BeFalse();
    }

    [Fact]
    public async Task should_provision_a_sequential_queue_with_the_single_active_consumer_argument()
    {
        // given
        var channel = Substitute.For<IChannel>();
        var connection = Substitute.For<IConnection>();
        connection.CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>()).Returns(channel);
        var pool = Substitute.For<IConnectionChannelPool>();
        pool.Exchange.Returns("test.exchange");
        pool.GetConnectionAsync(Arg.Any<CancellationToken>()).Returns(connection);
        var provisioner = new RabbitMqTopologyProvisioner(
            pool,
            Options.Create(
                new RabbitMqMessagingOptions
                {
                    HostName = "localhost",
                    UserName = "test_user",
                    Password = "test_pass",
                    ExchangeName = "test.exchange",
                }
            )
        );
        var topology = new MessagingTopology(
            [
                new TopologySubscription("orders", MessageLane.Queue, ConsumerSubscriptionKind.Competing, ["orders"])
                {
                    SingleActiveConsumer = true,
                },
                new TopologySubscription(
                    "invoices",
                    MessageLane.Queue,
                    ConsumerSubscriptionKind.Competing,
                    ["invoices"]
                ),
            ],
            []
        );

        // when
        await provisioner.ProvisionAsync(topology, AbortToken);

        // then
        await channel
            .Received(1)
            .QueueDeclareAsync(
                "queue.orders",
                true,
                false,
                false,
                Arg.Is<IDictionary<string, object?>>(a =>
                    a.ContainsKey("x-single-active-consumer") && Equals(a["x-single-active-consumer"], true)
                ),
                false,
                false,
                AbortToken
            );
        await channel
            .Received(1)
            .QueueDeclareAsync(
                "queue.invoices",
                true,
                false,
                false,
                Arg.Is<IDictionary<string, object?>>(a => !a.ContainsKey("x-single-active-consumer")),
                false,
                false,
                AbortToken
            );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_plan_only_allowed_queue_routes_from_restricted_host_declarations(bool useInlineSingleLanes)
    {
        // given — Queue-only worker, Bus-only publisher, and Both order declared on a RabbitMQ host
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseRabbitMq(rabbit =>
            {
                rabbit.HostName = "localhost";
                rabbit.UserName = "test_user";
                rabbit.Password = "test_pass";
            });
        });
        services.ConfigureMessaging(messaging =>
        {
            if (useInlineSingleLanes)
            {
                messaging.Message(QueueOnlyTask.Topic, MessageLanes.Queue);
                messaging.Message(BusOnlyNotice.Topic, MessageLanes.Bus);
            }
            else
            {
                messaging.Message(QueueOnlyTask.Topic, MessageLanes.Both);
                messaging.RestrictTo<QueueOnlyTask>(MessageLane.Queue);

                messaging.Message(BusOnlyNotice.Topic, MessageLanes.Both);
                messaging.RestrictTo<BusOnlyNotice>(MessageLane.Bus);
            }

            messaging.Message(UnrestrictedOrder.Topic, MessageLanes.Both);
        });

        using var provider = services.BuildServiceProvider();
        var topology = TransportTopologyProvisionerSource.BuildTopology(
            provider.GetRequiredService<MethodMatcherCache>(),
            provider.GetRequiredService<IMessageMetadataRegistry>(),
            provider.GetRequiredService<IMessagingCapabilityModel>()
        );

        // when
        var queues = RabbitMqTopologyProvisioner.Queues(topology);

        // then — Bus-only publisher plans no queue; Queue-only and unrestricted plan their Queue-lane queues
        queues.Select(q => q.Name).Should().BeEquivalentTo(["queue.workers.run", "queue.orders.placed"]);
    }

    [Fact]
    public async Task should_report_missing_queues_and_continue_inspecting_remaining_queues_in_get_status()
    {
        // given — first queue is missing (404 closes channel), second queue exists
        var connection = Substitute.For<IConnection>();
        var channelsCreated = 0;
        connection
            .CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref channelsCreated);
                var channel = Substitute.For<IChannel>();
                var open = true;
                channel.IsOpen.Returns(_ => open);
                channel
                    .QueueDeclarePassiveAsync("queue.alpha", Arg.Any<CancellationToken>())
                    .Returns<Task<QueueDeclareOk>>(_ =>
                    {
                        open = false;
                        return Task.FromException<QueueDeclareOk>(
                            new RabbitMQ.Client.Exceptions.OperationInterruptedException(
                                new RabbitMQ.Client.Events.ShutdownEventArgs(
                                    ShutdownInitiator.Peer,
                                    Constants.NotFound,
                                    "NOT_FOUND - no queue 'queue.alpha'"
                                )
                            )
                        );
                    });
                channel
                    .QueueDeclarePassiveAsync("queue.beta", Arg.Any<CancellationToken>())
                    .Returns(_ => Task.FromResult(new QueueDeclareOk("queue.beta", 3, 1)));
                return Task.FromResult(channel);
            });

        var pool = Substitute.For<IConnectionChannelPool>();
        pool.Exchange.Returns("test.exchange");
        pool.HostPrefix.Returns("");
        pool.GetConnectionAsync(Arg.Any<CancellationToken>()).Returns(connection);

        var provisioner = new RabbitMqTopologyProvisioner(
            pool,
            Options.Create(
                new RabbitMqMessagingOptions
                {
                    HostName = "localhost",
                    UserName = "test_user",
                    Password = "test_pass",
                    ExchangeName = "test.exchange",
                }
            )
        );
        var topology = new MessagingTopology(
            [
                new TopologySubscription("alpha", MessageLane.Queue, ConsumerSubscriptionKind.Competing, ["alpha"]),
                new TopologySubscription("beta", MessageLane.Queue, ConsumerSubscriptionKind.Competing, ["beta"]),
            ],
            []
        );

        // when
        var status = await provisioner.GetStatusAsync(topology, AbortToken);

        // then
        status.Should().Contain(new KeyValuePair<string, string>("queue.alpha", "missing"));
        status.Should().Contain(new KeyValuePair<string, string>("queue.beta", "3 messages, 1 consumers"));
        Volatile.Read(ref channelsCreated).Should().Be(2);
    }

    private sealed record QueueOnlyTask(string Id)
    {
        public static readonly SignalTopic<QueueOnlyTask> Topic = new("workers.run");
    }

    private sealed record BusOnlyNotice(string Id)
    {
        public static readonly SignalTopic<BusOnlyNotice> Topic = new("events.announced");
    }

    private sealed record UnrestrictedOrder(string Id)
    {
        public static readonly SignalTopic<UnrestrictedOrder> Topic = new("orders.placed");
    }
}
