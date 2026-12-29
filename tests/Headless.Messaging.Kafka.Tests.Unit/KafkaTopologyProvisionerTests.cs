// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class KafkaTopologyProvisionerTests : TestBase
{
    private static readonly MessagingTopology _OrdersTopology = new(
        [new TopologySubscription("orders", MessageLane.Queue, ConsumerSubscriptionKind.Competing, ["orders"])],
        [new TopologyMessage("orders", MessageLane.Queue), new TopologyMessage("invoices", MessageLane.Queue)]
    );

    private readonly IAdminClient _admin = Substitute.For<IAdminClient>();
    private int _adminClients;
    private readonly List<string[]> _described = [];

    [Fact]
    public void should_report_the_public_kind_constant()
    {
        // given
        var provisioner = _Create();

        // when
        var kind = provisioner.Kind;

        // then
        // The value is what an operator passes to 'resources provision -k', so the constant must not change it.
        kind.Should().Be(SetupMessagingKafka.TopologyResourceKind).And.Be("Kafka");
    }

    [Fact]
    public void should_own_only_the_topics_this_host_consumes()
    {
        // when — the host consumes "orders" and only publishes "invoices"
        var topics = KafkaTopologyProvisioner.Topics(_OrdersTopology);

        // then
        topics.Should().HaveCount(2);
        topics.Should().ContainSingle(t => t.Name == "orders").Which.Owned.Should().BeTrue();
        topics.Should().ContainSingle(t => t.Name == "invoices").Which.Owned.Should().BeFalse();
    }

    [Fact]
    public void should_skip_every_instance_and_bus_subscriptions()
    {
        // given
        var topology = new MessagingTopology(
            [
                new TopologySubscription("cache", MessageLane.Queue, ConsumerSubscriptionKind.EveryInstance, ["cache"]),
                new TopologySubscription("billing", MessageLane.Bus, ConsumerSubscriptionKind.Competing, ["paid"]),
                new TopologySubscription("orders", MessageLane.Queue, ConsumerSubscriptionKind.Competing, ["orders"]),
            ],
            [new TopologyMessage("paid", MessageLane.Bus)]
        );

        // when
        var topics = KafkaTopologyProvisioner.Topics(topology);

        // then
        topics.Should().ContainSingle().Which.Name.Should().Be("orders");
    }

    [Fact]
    public void should_put_the_host_prefix_in_front_of_every_topic()
    {
        // when
        var topics = KafkaTopologyProvisioner.Topics(_OrdersTopology, "wt1");

        // then
        topics.Select(t => t.Name).Should().Equal("wt1.invoices", "wt1.orders");
    }

    [Fact]
    public async Task should_create_every_topic_with_the_topic_options_when_provisioning()
    {
        // given
        var provisioner = _Create(options =>
        {
            options.TopicOptions.NumPartitions = 3;
            options.TopicOptions.ReplicationFactor = 2;
        });

        // when
        await provisioner.ProvisionAsync(_OrdersTopology, AbortToken);

        // then
        await _admin
            .Received(1)
            .CreateTopicsAsync(
                Arg.Is<IEnumerable<TopicSpecification>>(specs =>
                    specs.Select(s => s.Name).SequenceEqual(new[] { "invoices", "orders" })
                    && specs.All(s => s.NumPartitions == 3 && s.ReplicationFactor == 2)
                ),
                Arg.Any<CreateTopicsOptions>()
            );
    }

    [Fact]
    public async Task should_return_from_provisioning_only_after_reading_that_the_broker_serves_every_topic()
    {
        // when
        await _Create().ProvisionAsync(_OrdersTopology, AbortToken);

        // then — a consumer that subscribes right after the deploy step finds each topic
        _described.Should().ContainSingle().Which.Should().Equal("invoices", "orders");
    }

    [Fact]
    public async Task should_treat_existing_topics_as_provisioned()
    {
        // given — a second run finds every topic the first one created
        _admin
            .CreateTopicsAsync(Arg.Any<IEnumerable<TopicSpecification>>(), Arg.Any<CreateTopicsOptions>())
            .Returns<Task>(_ =>
                throw new CreateTopicsException([
                    new CreateTopicReport { Topic = "invoices", Error = new Error(ErrorCode.TopicAlreadyExists) },
                    new CreateTopicReport { Topic = "orders", Error = new Error(ErrorCode.NoError) },
                ])
            );

        // when
        var act = () => _Create().ProvisionAsync(_OrdersTopology, AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_fail_provisioning_when_the_broker_refuses_a_topic()
    {
        // given
        _admin
            .CreateTopicsAsync(Arg.Any<IEnumerable<TopicSpecification>>(), Arg.Any<CreateTopicsOptions>())
            .Returns<Task>(_ =>
                throw new CreateTopicsException([
                    new CreateTopicReport { Topic = "orders", Error = new Error(ErrorCode.TopicAuthorizationFailed) },
                ])
            );

        // when
        var act = () => _Create().ProvisionAsync(_OrdersTopology, AbortToken);

        // then
        await act.Should().ThrowAsync<CreateTopicsException>();
    }

    [Fact]
    public async Task should_open_no_admin_client_when_the_topology_needs_no_topic()
    {
        // given
        var provisioner = _Create();
        var empty = new MessagingTopology([], []);

        // when
        await provisioner.ProvisionAsync(empty, AbortToken);
        await provisioner.VerifyAsync(empty, AbortToken);
        await provisioner.PurgeAsync(_PublishOnly(), AbortToken);
        await provisioner.DeleteAsync(_PublishOnly(), AbortToken);
        var status = await provisioner.GetStatusAsync(empty, AbortToken);

        // then — a host that only publishes owns no topic, so purge and delete touch nothing
        status.Should().BeEmpty();
        _adminClients.Should().Be(0);
    }

    [Fact]
    public async Task should_delete_only_the_topics_this_host_consumes()
    {
        // given
        var provisioner = _Create();

        // when
        await provisioner.DeleteAsync(_OrdersTopology, AbortToken);

        // then
        await _admin
            .Received(1)
            .DeleteTopicsAsync(
                Arg.Is<IEnumerable<string>>(names => names.SequenceEqual(new[] { "orders" })),
                Arg.Any<DeleteTopicsOptions>()
            );
    }

    [Fact]
    public async Task should_treat_an_already_deleted_topic_as_deleted()
    {
        // given
        _admin
            .DeleteTopicsAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<DeleteTopicsOptions>())
            .Returns<Task>(_ =>
                throw new DeleteTopicsException([
                    new DeleteTopicReport { Topic = "orders", Error = new Error(ErrorCode.UnknownTopicOrPart) },
                ])
            );

        // when
        var act = () => _Create().DeleteAsync(_OrdersTopology, AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_fail_deletion_when_the_broker_refuses_it()
    {
        // given
        _admin
            .DeleteTopicsAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<DeleteTopicsOptions>())
            .Returns<Task>(_ =>
                throw new DeleteTopicsException([
                    new DeleteTopicReport { Topic = "orders", Error = new Error(ErrorCode.TopicAuthorizationFailed) },
                ])
            );

        // when
        var act = () => _Create().DeleteAsync(_OrdersTopology, AbortToken);

        // then
        await act.Should().ThrowAsync<DeleteTopicsException>();
    }

    [Fact]
    public void should_name_every_missing_topic_and_resources_provision()
    {
        // given
        TopicDescription[] descriptions =
        [
            new() { Name = "orders", Error = new Error(ErrorCode.UnknownTopicOrPart) },
            new() { Name = "invoices", Error = new Error(ErrorCode.NoError) },
            new() { Name = "payments", Error = new Error(ErrorCode.UnknownTopicOrPart) },
        ];

        // when
        var act = () => KafkaTopics.RequireExisting(descriptions);

        // then
        act.Should()
            .Throw<ResourceProvisioningException>()
            .WithMessage("Kafka topic 'orders', 'payments' does not exist. Run 'resources provision'*");
    }

    [Fact]
    public async Task should_not_mutate_main_config_and_should_strip_client_dotnet_keys_when_building_admin_client()
    {
        var options = new KafkaMessagingOptions
        {
            Servers = "default-broker:9092",
            MainConfig =
            {
                ["dotnet.producer.enable.delivery.reports"] = "true",
                ["dotnet.consumer.consume.result.fields"] = "none",
                ["socket.timeout.ms"] = "100",
            },
        };
        AdminClientConfig? capturedConfig = null;
        var provisioner = new KafkaTopologyProvisioner(
            Options.Create(options),
            config =>
            {
                capturedConfig = config;
                // Build a real AdminClient to prove librdkafka accepts the filtered config.
                using var real = KafkaTopics.BuildAdminClient(config);
                return _admin;
            },
            _DescribeServed
        );

        await provisioner.ProvisionAsync(_OrdersTopology, AbortToken);

        capturedConfig.Should().NotBeNull();
        capturedConfig!.BootstrapServers.Should().Be("default-broker:9092");
        options.MainConfig.Should().NotContainKey("bootstrap.servers");
    }

    private KafkaTopologyProvisioner _Create(Action<KafkaMessagingOptions>? configure = null)
    {
        var options = new KafkaMessagingOptions { Servers = "localhost:9092" };
        configure?.Invoke(options);

        return new KafkaTopologyProvisioner(
            Options.Create(options),
            _ =>
            {
                _adminClients++;
                return _admin;
            },
            _DescribeServed
        );
    }

    // The broker serves every topic it is asked about, with one led partition each.
    private Task<List<TopicDescription>> _DescribeServed(
        IAdminClient admin,
        IReadOnlyCollection<string> names,
        CancellationToken cancellationToken
    )
    {
        _described.Add([.. names]);

        return Task.FromResult<List<TopicDescription>>([
            .. names.Select(static name => new TopicDescription
            {
                Name = name,
                Error = new Error(ErrorCode.NoError),
                Partitions =
                [
                    new TopicPartitionInfo
                    {
                        Partition = 0,
                        Leader = new Node
                        {
                            Id = 1,
                            Host = "broker",
                            Port = 9092,
                        },
                    },
                ],
            }),
        ]);
    }

    private static MessagingTopology _PublishOnly() => new([], [new TopologyMessage("invoices", MessageLane.Queue)]);
}
