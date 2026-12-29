// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Nats;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using MsOptions = Microsoft.Extensions.Options;

namespace Tests;

public sealed class NatsTopologyProvisionerTests : TestBase
{
    private static readonly string[] _Writes =
    [
        nameof(INatsJSContext.CreateStreamAsync),
        nameof(INatsJSContext.UpdateStreamAsync),
        nameof(INatsJSContext.DeleteStreamAsync),
        nameof(INatsJSContext.PurgeStreamAsync),
        nameof(INatsJSContext.CreateConsumerAsync),
        nameof(INatsJSContext.CreateOrUpdateConsumerAsync),
        nameof(INatsJSContext.DeleteConsumerAsync),
    ];

    private readonly NatsMessagingOptions _options = new();
    private readonly FakeJetStream _broker = new();
    private readonly NatsTopologyProvisioner _provisioner;

    // A Bus identity that consumes two messages, a Queue message, a Bus cache every instance reads, and a Bus message
    // the host only publishes.
    private static readonly MessagingTopology _Topology = new(
        [
            new TopologySubscription(
                "billing",
                MessageLane.Bus,
                ConsumerSubscriptionKind.Competing,
                ["orders.placed", "orders.cancelled"]
            ),
            new TopologySubscription(
                "invoices.issue",
                MessageLane.Queue,
                ConsumerSubscriptionKind.Competing,
                ["invoices.issue"]
            ),
            new TopologySubscription(
                "cache",
                MessageLane.Bus,
                ConsumerSubscriptionKind.EveryInstance,
                ["prices.changed"]
            ),
        ],
        [new TopologyMessage("audit.logged", MessageLane.Bus)]
    );

    public NatsTopologyProvisionerTests()
    {
        _provisioner = _CreateProvisioner(_options, _broker);
    }

    [Fact]
    public void should_report_the_public_kind_constant()
    {
        // The value is what an operator passes to 'resources provision -k', so the constant must not change it.
        _provisioner.Kind.Should().Be(SetupMessagingNats.TopologyResourceKind).And.Be("NatsJetStream");
    }

    [Fact]
    public void should_plan_a_stream_per_message_and_durables_only_for_competing_subscriptions()
    {
        // when
        var plan = _provisioner.Plan(_Topology);

        // then - every message has a stream, the every-instance and publish-only ones included
        plan.Streams.Select(s => s.Spec.Name)
            .Should()
            .BeEquivalentTo(
                _StreamName(MessageLane.Bus, "orders.placed"),
                _StreamName(MessageLane.Bus, "prices.changed"),
                _StreamName(MessageLane.Bus, "audit.logged"),
                _StreamName(MessageLane.Queue, "invoices.issue")
            );

        // and the Bus identity shares one durable across its messages; the every-instance cache has none
        plan.Durables.Should().HaveCount(2);
        plan.Durables.Should()
            .ContainSingle(d => d.Lane == MessageLane.Bus)
            .Which.Binding.Durable.Should()
            .Be(_BusDurable("billing"));
        plan.Durables.Should()
            .ContainSingle(d => d.Lane == MessageLane.Queue)
            .Which.Stream.Should()
            .Be(_StreamName(MessageLane.Queue, "invoices.issue"));
    }

    [Fact]
    public async Task should_create_every_stream_before_any_durable()
    {
        // when
        await _provisioner.ProvisionAsync(_Topology, AbortToken);

        // then
        _broker.Streams.Keys.Should().HaveCount(4);
        _broker.Consumers.Keys.Should().HaveCount(2);
        var calls = _broker.Context.ReceivedCalls().Select(c => c.GetMethodInfo().Name).ToList();
        calls
            .FindLastIndex(n => string.Equals(n, nameof(INatsJSContext.CreateStreamAsync), StringComparison.Ordinal))
            .Should()
            .BeLessThan(
                calls.FindIndex(n =>
                    string.Equals(n, nameof(INatsJSContext.CreateConsumerAsync), StringComparison.Ordinal)
                )
            );
    }

    [Fact]
    public async Task should_leave_an_already_provisioned_topology_unchanged()
    {
        // given
        await _provisioner.ProvisionAsync(_Topology, AbortToken);
        var streams = _broker.Streams.ToDictionary();
        var consumers = _broker.Consumers.ToDictionary();

        // when
        await _provisioner.ProvisionAsync(_Topology, AbortToken);

        // then - no stream is created or updated again, and the same durables remain
        await _broker.Context.Received(4).CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
        await _broker.Context.DidNotReceive().UpdateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
        _broker.Streams.Should().BeEquivalentTo(streams);
        _broker.Consumers.Keys.Should().BeEquivalentTo(consumers.Keys);
    }

    [Fact]
    public async Task should_fail_verify_with_the_deploy_step_when_nothing_is_provisioned()
    {
        // when
        var act = () => _provisioner.VerifyAsync(_Topology, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*stream*does not exist*resources provision*");
        _WriteCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_pass_verify_with_one_stream_listing_and_one_consumer_listing_per_durable_stream()
    {
        // given
        await _provisioner.ProvisionAsync(_Topology, AbortToken);
        _broker.Context.ClearReceivedCalls();

        // when
        await _provisioner.VerifyAsync(_Topology, AbortToken);

        // then - verify only reads, and its reads do not grow with the number of streams or durables
        _WriteCalls().Should().BeEmpty();
        _broker.Context.Received(1).ListStreamsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>());
        _broker.Context.Received(2).ListConsumersAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _broker
            .Context.DidNotReceive()
            .GetStreamAsync(Arg.Any<string>(), Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_verify_when_a_durable_is_missing()
    {
        // given
        await _provisioner.ProvisionAsync(_Topology, AbortToken);
        var queueStream = _StreamName(MessageLane.Queue, "invoices.issue");
        _broker.Consumers.Remove(
            _broker.Consumers.Keys.Single(k => string.Equals(k.Stream, queueStream, StringComparison.Ordinal))
        );
        _broker.Context.ClearReceivedCalls();

        // when
        var act = () => _provisioner.VerifyAsync(_Topology, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*durable consumer '{queueStream}/*does not exist*resources provision*");
        _WriteCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_verify_when_a_durable_filters_on_other_subjects()
    {
        // given - an operator narrowed the Bus durable to one of the two subjects it reads
        await _provisioner.ProvisionAsync(_Topology, AbortToken);
        var key = (_StreamName(MessageLane.Bus, "orders.placed"), _BusDurable("billing"));
        var live = _broker.Consumers[key];
        _broker.Consumers[key] = live with { FilterSubject = live.FilterSubjects!.First(), FilterSubjects = null };

        // when
        var act = () => _provisioner.VerifyAsync(_Topology, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("*filters on other subjects*resources provision*");
    }

    [Theory]
    [InlineData(ConsumerConfigAckPolicy.All)]
    [InlineData(ConsumerConfigAckPolicy.None)]
    public async Task should_fail_verify_when_a_durable_does_not_use_explicit_ack_policy(
        ConsumerConfigAckPolicy ackPolicy
    )
    {
        // given - a live durable on the broker uses a non-Explicit acknowledgement policy
        await _provisioner.ProvisionAsync(_Topology, AbortToken);
        var key = (_StreamName(MessageLane.Bus, "orders.placed"), _BusDurable("billing"));
        _broker.Consumers[key] = _broker.Consumers[key] with { AckPolicy = ackPolicy };

        // when
        var act = () => _provisioner.VerifyAsync(_Topology, AbortToken);

        // then
        await act.Should().ThrowAsync<ResourceProvisioningException>().WithMessage("*AckPolicy*Explicit*");
    }

    [Theory]
    [InlineData(ConsumerConfigAckPolicy.All)]
    [InlineData(ConsumerConfigAckPolicy.None)]
    public void should_reject_consumer_options_ack_policy_override_when_plan(ConsumerConfigAckPolicy ackPolicy)
    {
        // given
        var options = new NatsMessagingOptions { ConsumerOptions = config => config.AckPolicy = ackPolicy };
        var provisioner = _CreateProvisioner(options, _broker);

        // when
        var act = () => provisioner.Plan(_Topology);

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*provider-owned*AckPolicy*")
            .Where(ex => !ex.Message.Contains("may configure acknowledgement,", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_purge_queue_subjects_and_restart_bus_durables_without_deleting_a_stream()
    {
        // given
        await _provisioner.ProvisionAsync(_Topology, AbortToken);
        _broker.Context.ClearReceivedCalls();
        var queueStream = _StreamName(MessageLane.Queue, "invoices.issue");
        var busStream = _StreamName(MessageLane.Bus, "orders.placed");

        // when
        await _provisioner.PurgeAsync(_Topology, AbortToken);

        // then - the Queue subject is purged from its stream; the Bus stream keeps other services' copies
        await _broker
            .Context.Received(1)
            .PurgeStreamAsync(
                queueStream,
                Arg.Is<StreamPurgeRequest>(r => r.Filter!.Contains("invoices.issue", StringComparison.Ordinal)),
                Arg.Any<CancellationToken>()
            );
        await _broker
            .Context.DidNotReceive()
            .PurgeStreamAsync(busStream, Arg.Any<StreamPurgeRequest>(), Arg.Any<CancellationToken>());
        await _broker
            .Context.Received(1)
            .DeleteConsumerAsync(busStream, _BusDurable("billing"), Arg.Any<CancellationToken>());
        _broker.Consumers.Keys.Should().Contain((busStream, _BusDurable("billing")));
        await _broker.Context.DidNotReceive().DeleteStreamAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_fail_purge_with_provisioning_error_when_a_bus_stream_does_not_exist()
    {
        // given - a Bus-only topology with no streams provisioned on the broker
        var topology = new MessagingTopology(
            [
                new TopologySubscription(
                    "billing",
                    MessageLane.Bus,
                    ConsumerSubscriptionKind.Competing,
                    ["orders.placed"]
                ),
            ],
            []
        );

        // when
        var act = () => _provisioner.PurgeAsync(topology, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*stream '{_StreamName(MessageLane.Bus, "orders.placed")}'*resources provision*");
    }

    [Fact]
    public async Task should_fail_purge_with_provisioning_error_when_a_bus_durable_does_not_exist()
    {
        // given - the Bus stream exists, but the durable has not been provisioned
        var busStream = _StreamName(MessageLane.Bus, "orders.placed");
        _broker.Streams[busStream] = new StreamConfig { Name = busStream, Subjects = ["headless.bus.orders.>"] };
        var topology = new MessagingTopology(
            [
                new TopologySubscription(
                    "billing",
                    MessageLane.Bus,
                    ConsumerSubscriptionKind.Competing,
                    ["orders.placed"]
                ),
            ],
            []
        );

        // when
        var act = () => _provisioner.PurgeAsync(topology, AbortToken);

        // then
        await act.Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"*durable consumer '{busStream}/{_BusDurable("billing")}'*resources provision*");
        _broker.Consumers.Should().BeEmpty();
    }

    [Fact]
    public async Task should_delete_only_this_hosts_durables_and_keep_every_stream()
    {
        // given - another service also reads the Bus orders stream, and no other consumer reads the Queue stream
        await _provisioner.ProvisionAsync(_Topology, AbortToken);
        var busStream = _StreamName(MessageLane.Bus, "orders.placed");
        _broker.Consumers[(busStream, "bus_shipping")] = new ConsumerConfig("bus_shipping");
        var streamsBefore = _broker.Streams.Keys.ToList();

        // when
        await _provisioner.DeleteAsync(_Topology, AbortToken);

        // then - a stream may still hold messages for a service whose consumer the broker cannot see
        _broker.Consumers.Keys.Should().Equal((busStream, "bus_shipping"));
        _broker.Streams.Keys.Should().BeEquivalentTo(streamsBefore);
        _broker.Streams.Keys.Should().Contain(_StreamName(MessageLane.Queue, "invoices.issue"));
        await _broker.Context.DidNotReceive().DeleteStreamAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_finish_a_delete_when_nothing_exists()
    {
        // when
        var act = () => _provisioner.DeleteAsync(_Topology, AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_skip_a_bound_stream_on_purge_and_delete()
    {
        // given - the Queue message lives on a stream managed outside the application
        var options = new NatsMessagingOptions();
        options.Streams.Bind("INVOICES", "headless.queue.invoices.>");
        var broker = new FakeJetStream();
        broker.Streams["INVOICES"] = new StreamConfig { Name = "INVOICES", Subjects = ["headless.queue.invoices.>"] };
        var provisioner = _CreateProvisioner(options, broker);
        var topology = new MessagingTopology(
            [
                new TopologySubscription(
                    "invoices.issue",
                    MessageLane.Queue,
                    ConsumerSubscriptionKind.Competing,
                    ["invoices.issue"]
                ),
            ],
            []
        );
        await provisioner.ProvisionAsync(topology, AbortToken);

        // when
        await provisioner.PurgeAsync(topology, AbortToken);
        await provisioner.DeleteAsync(topology, AbortToken);

        // then
        await broker
            .Context.DidNotReceive()
            .PurgeStreamAsync(Arg.Any<string>(), Arg.Any<StreamPurgeRequest>(), Arg.Any<CancellationToken>());
        await broker.Context.DidNotReceive().CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>());
        broker.Streams.Keys.Should().Equal("INVOICES");
        broker.Consumers.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_each_stream_and_durable_as_missing_before_provisioning()
    {
        // when
        var status = await _provisioner.GetStatusAsync(_Topology, AbortToken);

        // then
        status.Should().HaveCount(6).And.OnlyContain(entry => entry.Value == "missing");
    }

    [Fact]
    public async Task should_report_message_and_consumer_counts_after_provisioning()
    {
        // given
        await _provisioner.ProvisionAsync(_Topology, AbortToken);
        var busStream = _StreamName(MessageLane.Bus, "orders.placed");

        // when
        var status = (await _provisioner.GetStatusAsync(_Topology, AbortToken)).ToDictionary();

        // then
        status[busStream].Should().Be("0 messages, 1 consumers");
        status[_StreamName(MessageLane.Bus, "audit.logged")].Should().Be("0 messages, 0 consumers");
        status[$"{busStream}/{_BusDurable("billing")}"].Should().Be("0 pending, 0 unacknowledged");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_omit_derived_bus_stream_for_queue_only_external_subject_and_keep_bus_only_publisher_stream(
        bool useInlineSingleLanes
    )
    {
        // given — a real host topology built from a Queue-only external raw contract, a Bus-only publisher, and a
        // Both contract beside an owned external Bus dispatch stream
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseNats(nats =>
            {
                nats.Servers = "nats://localhost:4222";
                nats.Streams.Own("EXTERNAL_WORK", s => s.Subjects("acme.*.runs.*.result"));
                nats.Streams.Own("BUS_DISPATCH", s => s.Subjects("headless.bus.acme.*.runs.*.dispatch"));
            });
        });
        services.ConfigureMessaging(messaging =>
        {
            if (useInlineSingleLanes)
            {
                messaging
                    .Message(QueueOnlyWorker.Topic, MessageLanes.Queue)
                    .OnQueue(queue => queue.RawPayload().UseNats(nats => nats.ExternalSubject("acme.*.runs.*.result")));

                messaging.Message(BusOnlyPublisherEvent.Topic, MessageLanes.Bus);
            }
            else
            {
                messaging
                    .Message(QueueOnlyWorker.Topic, MessageLanes.Both)
                    .OnQueue(queue => queue.RawPayload().UseNats(nats => nats.ExternalSubject("acme.*.runs.*.result")));
                messaging.RestrictTo<QueueOnlyWorker>(MessageLane.Queue);

                messaging.Message(BusOnlyPublisherEvent.Topic, MessageLanes.Both);
                messaging.RestrictTo<BusOnlyPublisherEvent>(MessageLane.Bus);
            }

            messaging.Message(UnrestrictedOrder.Topic, MessageLanes.Both);
        });

        using var provider = services.BuildServiceProvider();
        var topology = Headless.Messaging.Internal.TransportTopologyProvisionerSource.BuildTopology(
            provider.GetRequiredService<MethodMatcherCache>(),
            provider.GetRequiredService<IMessageMetadataRegistry>(),
            provider.GetRequiredService<IMessagingCapabilityModel>()
        );
        var provisioner = new NatsTopologyProvisioner(
            () => _broker.Context,
            provider.GetRequiredService<NatsStreamProvisioner>(),
            provider.GetRequiredService<MsOptions.IOptions<NatsMessagingOptions>>().Value,
            provider.GetRequiredService<NatsExternalSubjects>(),
            provider
        );

        // when
        var plan = provisioner.Plan(topology);

        // then — NO derived Bus stream for "acme.worker"; Bus-only publisher owns only its Bus stream; unrestricted owns both
        plan.Streams.SelectMany(s => s.Spec.Subjects)
            .Should()
            .NotContain(subject => subject.Contains("headless.bus.acme.>", StringComparison.Ordinal))
            .And.Contain("headless.bus.events.>")
            .And.NotContain(subject => subject.Contains("headless.queue.events.>", StringComparison.Ordinal))
            .And.Contain("headless.bus.orders.>")
            .And.Contain("headless.queue.orders.>");
    }

    private sealed record QueueOnlyWorker(string Id)
    {
        public static readonly SignalTopic<QueueOnlyWorker> Topic = new("acme.worker");
    }

    private sealed record BusOnlyPublisherEvent(string Id)
    {
        public static readonly SignalTopic<BusOnlyPublisherEvent> Topic = new("events.announced");
    }

    private sealed record UnrestrictedOrder(string Id)
    {
        public static readonly SignalTopic<UnrestrictedOrder> Topic = new("orders.placed");
    }

    private List<string> _WriteCalls() =>
        [.. _broker.Context.ReceivedCalls().Select(c => c.GetMethodInfo().Name).Where(_Writes.Contains)];

    private string _StreamName(MessageLane lane, string messageName) =>
        new NatsStreamProvisioner(MsOptions.Options.Create(_options)).StreamName(lane, messageName);

    private string _BusDurable(string identity) => NatsPhysicalAddress.BusDurable(_options.HostPrefix, identity);

    private static NatsTopologyProvisioner _CreateProvisioner(NatsMessagingOptions options, FakeJetStream broker) =>
        new(
            () => broker.Context,
            new NatsStreamProvisioner(MsOptions.Options.Create(options)),
            options,
            NatsExternalSubjects.Empty,
            new ServiceCollection().BuildServiceProvider()
        );

    /// <summary>A JetStream server that keeps its streams and consumers in memory.</summary>
    private sealed class FakeJetStream
    {
        public Dictionary<string, StreamConfig> Streams { get; } = [with(StringComparer.Ordinal)];

        public Dictionary<(string Stream, string Name), ConsumerConfig> Consumers { get; } = [];

        public INatsJSContext Context { get; } = Substitute.For<INatsJSContext>();

        public FakeJetStream()
        {
            Context
                .GetStreamAsync(Arg.Any<string>(), Arg.Any<StreamInfoRequest?>(), Arg.Any<CancellationToken>())
                .Returns(call => new ValueTask<INatsJSStream>(_Stream(_RequireStream(call.ArgAt<string>(0)))));
            Context
                .CreateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var config = call.Arg<StreamConfig>();
                    Streams.TryAdd(config.Name!, config);
                    return new ValueTask<INatsJSStream>(_Stream(config.Name!));
                });
            Context
                .UpdateStreamAsync(Arg.Any<StreamConfig>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var config = call.Arg<StreamConfig>();
                    Streams[_RequireStream(config.Name!)] = config;
                    // The provisioner discards the updated stream, and NatsJSStream cannot be substituted.
                    return new ValueTask<NatsJSStream>(result: null!);
                });
            Context
                .DeleteStreamAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call => new ValueTask<bool>(Streams.Remove(_RequireStream(call.ArgAt<string>(0)))));
            Context
                .PurgeStreamAsync(Arg.Any<string>(), Arg.Any<StreamPurgeRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    _RequireStream(call.ArgAt<string>(0));
                    return new ValueTask<StreamPurgeResponse>(new StreamPurgeResponse { Success = true });
                });
            Context
                .ListStreamsAsync(Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(_ => Streams.Keys.ToList().Select(_Stream).ToAsyncEnumerable());
            Context
                .ListConsumersAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var stream = _RequireStream(call.ArgAt<string>(0));
                    return Consumers
                        .Where(c => string.Equals(c.Key.Stream, stream, StringComparison.Ordinal))
                        .Select(c => _Consumer(stream, c.Value))
                        .ToList()
                        .ToAsyncEnumerable();
                });
            Context
                .GetConsumerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var stream = _RequireStream(call.ArgAt<string>(0));
                    return Consumers.TryGetValue((stream, call.ArgAt<string>(1)), out var config)
                        ? new ValueTask<INatsJSConsumer>(_Consumer(stream, config))
                        : throw _Error(10014);
                });
            Context
                .CreateConsumerAsync(Arg.Any<string>(), Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>())
                .Returns(call => _PutConsumer(call.ArgAt<string>(0), call.Arg<ConsumerConfig>()));
            Context
                .CreateOrUpdateConsumerAsync(Arg.Any<string>(), Arg.Any<ConsumerConfig>(), Arg.Any<CancellationToken>())
                .Returns(call => _PutConsumer(call.ArgAt<string>(0), call.Arg<ConsumerConfig>()));
            Context
                .DeleteConsumerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var stream = _RequireStream(call.ArgAt<string>(0));
                    return Consumers.Remove((stream, call.ArgAt<string>(1)))
                        ? new ValueTask<bool>(true)
                        : throw _Error(10014);
                });
        }

        private ValueTask<INatsJSConsumer> _PutConsumer(string stream, ConsumerConfig config)
        {
            _RequireStream(stream);
            Consumers[(stream, config.Name!)] = config;
            return new ValueTask<INatsJSConsumer>(_Consumer(stream, config));
        }

        private string _RequireStream(string name) => Streams.ContainsKey(name) ? name : throw _Error(10059);

        private INatsJSStream _Stream(string name)
        {
            var stream = Substitute.For<INatsJSStream>();
            stream.Info.Returns(
                new StreamInfo
                {
                    Config = Streams[name],
                    State = new StreamState
                    {
                        ConsumerCount = Consumers.Keys.Count(k =>
                            string.Equals(k.Stream, name, StringComparison.Ordinal)
                        ),
                    },
                }
            );
            return stream;
        }

        private static INatsJSConsumer _Consumer(string stream, ConsumerConfig config)
        {
            var consumer = Substitute.For<INatsJSConsumer>();
            consumer.Info.Returns(
                new ConsumerInfo
                {
                    StreamName = stream,
                    Name = config.Name!,
                    Config = config,
                }
            );
            return consumer;
        }

        // A missing stream or consumer both answer 404; the error code tells them apart.
        private static NatsJSApiException _Error(int errCode) => new(new ApiError { Code = 404, ErrCode = errCode });
    }
}
