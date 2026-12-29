// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.RabbitMq;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Tests;

public sealed class RabbitMqConsumerClientTests : TestBase
{
    private readonly IConnectionChannelPool _pool;
    private readonly IConnection _connection;
    private readonly IChannel _channel;
    private readonly IOptions<RabbitMqMessagingOptions> _options;
    private readonly IServiceProvider _serviceProvider;

    protected override async ValueTask DisposeAsyncCore()
    {
        await _connection.DisposeAsync();
        await _channel.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    public RabbitMqConsumerClientTests()
    {
        _pool = Substitute.For<IConnectionChannelPool>();
        _connection = Substitute.For<IConnection>();
        _channel = Substitute.For<IChannel>();
        _options = Options.Create(
            new RabbitMqMessagingOptions
            {
                HostName = "localhost",
                Port = 5672,
                UserName = "test_user",
                Password = "test_pass",
            }
        );
        _serviceProvider = new ServiceCollection().BuildServiceProvider();

        _pool.Exchange.Returns("test.exchange");
        _pool.GetConnectionAsync(Arg.Any<CancellationToken>()).Returns(_connection);
        _connection
            .CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_channel);
    }

    [Fact]
    public async Task should_have_correct_broker_address()
    {
        await using var client = _CreateClient();

        client.BrokerAddress.Name.Should().Be("rabbitmq");
        client.BrokerAddress.Endpoint.Should().Be("localhost:5672");
    }

    [Fact]
    public async Task should_create_channel_on_connect()
    {
        await using var client = _CreateClient();

        await client.ConnectAsync(AbortToken);

        await _connection.ReceivedWithAnyArgs(1).CreateChannelAsync(default, AbortToken);
        await _channel
            .Received(1)
            .ExchangeDeclareAsync(
                "test.exchange.bus",
                RabbitMqMessagingOptions.ExchangeType,
                true,
                false,
                null,
                false,
                false,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_use_consumer_prefetch_config_for_basic_qos()
    {
        await using var client = _CreateClient(consumerConfig: new RabbitMqConsumerConfig(20));

        await _WhileListeningAsync(client, async () =>
        {
            await _channel.Received(1).BasicQosAsync(0, 20, false, Arg.Any<CancellationToken>());
            await _channel.ReceivedWithAnyArgs(1).BasicQosAsync(0u, 0, false, AbortToken);
        });
    }

    [Theory]
    [InlineData((byte)0, (ushort)4)]
    [InlineData((byte)1, (ushort)4)]
    [InlineData((byte)8, (ushort)32)]
    [InlineData(byte.MaxValue, (ushort)1020)]
    public async Task should_default_prefetch_to_four_per_handler_slot_when_no_prefetch_is_configured(
        byte concurrency,
        ushort expectedPrefetch
    )
    {
        await using var client = _CreateClient(concurrency: concurrency);

        await _WhileListeningAsync(client, () =>
            _channel.Received(1).BasicQosAsync(0, expectedPrefetch, false, Arg.Any<CancellationToken>())
        );
    }

    [Fact]
    public async Task should_open_every_instance_client_on_its_own_connection_without_declaring_a_queue()
    {
        var ownedConnection = _UseOwnedConnectionWithServerNamedQueue();
        await using var client = _CreateEveryInstanceClient();

        await client.ConnectAsync(AbortToken);

        // The topology-only client the core opens stops here, so nothing per process may exist yet.
        await _pool.DidNotReceiveWithAnyArgs().GetConnectionAsync(AbortToken);
        await ownedConnection.ReceivedWithAnyArgs(1).CreateChannelAsync(default, AbortToken);
        await _channel
            .DidNotReceiveWithAnyArgs()
            .QueueDeclareAsync(string.Empty, false, false, false, null, false, false, AbortToken);
    }

    [Fact]
    public async Task should_bind_every_routing_key_to_one_server_named_exclusive_queue_when_every_instance_subscribes()
    {
        _UseOwnedConnectionWithServerNamedQueue();
        await using var client = _CreateEveryInstanceClient();

        await client.SubscribeAsync(["orders.created", "orders.cancelled"], AbortToken);

        var declared = _SingleQueueDeclareCall();
        declared.Queue.Should().BeEmpty();
        declared.Durable.Should().BeFalse();
        declared.Exclusive.Should().BeTrue();
        // Pausing cancels the only consumer and must not delete the queue.
        declared.AutoDelete.Should().BeFalse();
        declared.Passive.Should().BeFalse();
        declared.NoWait.Should().BeFalse();
        declared.Arguments.Should().ContainSingle().Which.Key.Should().Be("x-message-ttl");
        await _AssertQueueBoundAsync("amq.gen-every", "test.exchange.bus", "bus.orders.created");
        await _AssertQueueBoundAsync("amq.gen-every", "test.exchange.bus", "bus.orders.cancelled");
    }

    [Fact]
    public async Task should_close_its_own_connection_when_every_instance_client_disposes()
    {
        var ownedConnection = _UseOwnedConnectionWithServerNamedQueue();
        await using var client = _CreateEveryInstanceClient();
        await client.ConnectAsync(AbortToken);

        await client.DisposeAsync();

        await ownedConnection.ReceivedWithAnyArgs(1).CloseAsync(0, string.Empty, TimeSpan.Zero, false, AbortToken);
        await ownedConnection.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_dispose_late_channel_when_shutdown_runs_during_competing_connect()
    {
        var createEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateChannel = Substitute.For<IChannel>();
        _connection
            .CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                createEntered.TrySetResult();
                return releaseCreate.Task;
            });

        await using var client = _CreateClient(provisionsTopology: false);
        var connectTask = client.ConnectAsync(AbortToken);
        await createEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);
        releaseCreate.TrySetResult(lateChannel);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await lateChannel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_close_and_dispose_late_owned_connection_when_shutdown_runs_during_every_instance_connect()
    {
        var createEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource<IConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateConnection = Substitute.For<IConnection>();
        _pool
            .CreateNonRecoveringConnectionAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                createEntered.TrySetResult();
                return releaseCreate.Task;
            });

        await using var client = _CreateEveryInstanceClient();
        var connectTask = client.ConnectAsync(AbortToken);
        await createEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);
        releaseCreate.TrySetResult(lateConnection);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await lateConnection.DidNotReceiveWithAnyArgs().CreateChannelAsync(default, AbortToken);
        await lateConnection.ReceivedWithAnyArgs(1).CloseAsync(0, string.Empty, TimeSpan.Zero, false, AbortToken);
        await lateConnection.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_dispose_late_channel_when_shutdown_runs_after_every_instance_connection_opened()
    {
        var createChannelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChannel = new TaskCompletionSource<IChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownedConnection = Substitute.For<IConnection>();
        var lateChannel = Substitute.For<IChannel>();
        _pool.CreateNonRecoveringConnectionAsync(Arg.Any<CancellationToken>()).Returns(ownedConnection);
        ownedConnection
            .CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                createChannelEntered.TrySetResult();
                return releaseChannel.Task;
            });

        await using var client = _CreateEveryInstanceClient();
        var connectTask = client.ConnectAsync(AbortToken);
        await createChannelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);
        releaseChannel.TrySetResult(lateChannel);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        await ownedConnection.ReceivedWithAnyArgs(1).CloseAsync(0, string.Empty, TimeSpan.Zero, false, AbortToken);
        await ownedConnection.Received(1).DisposeAsync();
        await lateChannel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_declare_every_instance_queue_with_a_one_minute_ttl_whatever_the_competing_queue_arguments()
    {
        // Competing queue arguments that must not reach a per-process queue.
        var options = _CreateOptions(args =>
        {
            args.MessageLifetime = TimeSpan.FromDays(10);
            args.QueueMode = "lazy";
            args.QueueType = "quorum";
        });
        _UseOwnedConnectionWithServerNamedQueue();
        await using var client = _CreateEveryInstanceClient(options);

        await client.SubscribeAsync(["orders.created"], AbortToken);

        // A stalled or paused queue never replays more than a minute of per-process state.
        var declared = _SingleQueueDeclareCall();
        declared.Queue.Should().BeEmpty();
        declared.Durable.Should().BeFalse();
        declared.Exclusive.Should().BeTrue();
        declared.AutoDelete.Should().BeFalse();
        declared
            .Arguments.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<string, object?>("x-message-ttl", 60_000));
    }

    [Fact]
    public async Task should_fail_every_instance_listening_for_a_rebuild_when_its_channel_shuts_down()
    {
        _UseOwnedConnectionWithServerNamedQueue();
        var client = _CreateEveryInstanceClient();
        try
        {
            client.AttachCallbacks(onMessage: (_, _) => Task.CompletedTask, onLog: _ => { });
            await client.SubscribeAsync(["orders.created"], AbortToken);
            var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
            await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            _channel.ChannelShutdownAsync += Raise.Event<AsyncEventHandler<ShutdownEventArgs>>(
                _channel,
                new ShutdownEventArgs(ShutdownInitiator.Peer, 320, "CONNECTION_FORCED")
            );

            var act = () => listening.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            (await act.Should().ThrowAsync<BrokerConnectionException>())
                .WithInnerException<InvalidOperationException>()
                .WithMessage("*CONNECTION_FORCED*");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task should_fail_every_instance_listening_for_a_rebuild_when_the_broker_cancels_its_consumer()
    {
        _UseOwnedConnectionWithServerNamedQueue();
        var client = _CreateEveryInstanceClient();
        try
        {
            client.AttachCallbacks(onMessage: (_, _) => Task.CompletedTask, onLog: _ => { });
            await client.SubscribeAsync(["orders.created"], AbortToken);
            var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
            await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            var consumer = _ConsumerPassedToBasicConsume();

            // An operator deleted the queue: the broker cancels the consumer and the channel stays open.
            await consumer.HandleBasicCancelAsync("amq.ctag-every", AbortToken);

            var act = () => listening.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            (await act.Should().ThrowAsync<BrokerConnectionException>())
                .WithInnerException<InvalidOperationException>()
                .WithMessage("*amq.ctag-every*");
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(MessageLane.Queue)]
    [InlineData(MessageLane.Bus)]
    public async Task should_end_listening_without_reporting_an_outage_when_the_broker_cancels_a_competing_consumer(
        MessageLane lane
    )
    {
        // given
        var client = new RabbitMqConsumerClient(
            "test-group",
            1,
            _pool,
            _options,
            _serviceProvider,
            provisionsTopology: false,
            lane: lane
        );

        try
        {
            _ConfigureBasicConsume("amq.ctag-1");
            client.AttachCallbacks(onMessage: (_, _) => Task.CompletedTask, onLog: _ => { });
            await client.SubscribeAsync(["orders.created"], AbortToken);
            var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
            await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            // when - the queue was deleted or its node went away: the broker cancels the consumer, the channel stays
            // open
            await _ConsumerPassedToBasicConsume().HandleBasicCancelAsync("amq.ctag-1", AbortToken);

            // then - not a BrokerConnectionException, which the core would count as a broker outage
            var act = () => listening.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            (await act.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage(
                "*'test-group'*the broker cancelled consumer 'amq.ctag-1'*"
            );
        }
        finally
        {
            await client.DisposeAsync();
        }
    }

    [Fact]
    public async Task should_keep_listening_when_the_broker_confirms_its_own_cancel_on_pause()
    {
        // given
        await using var client = new RabbitMqConsumerClient(
            "test-group",
            1,
            _pool,
            _options,
            _serviceProvider,
            provisionsTopology: false,
            lane: MessageLane.Queue
        );
        _ConfigureBasicConsume("amq.ctag-1");
        client.AttachCallbacks(onMessage: (_, _) => Task.CompletedTask, onLog: _ => { });
        await client.SubscribeAsync(["orders.created"], AbortToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // when - the pause cancels the consumer, and the broker answers with basic.cancel-ok
        await client.PauseAsync(AbortToken);
        await _ConsumerPassedToBasicConsume().HandleBasicCancelOkAsync("amq.ctag-1", AbortToken);

        // then - the cancel was the client's own, so listening ends only when the caller stops it, without a fault
        await cts.CancelAsync();
        await listening.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
    }

    private IAsyncBasicConsumer _ConsumerPassedToBasicConsume()
    {
        return _channel
            .ReceivedCalls()
            .First(c =>
                string.Equals(c.GetMethodInfo().Name, nameof(IChannel.BasicConsumeAsync), StringComparison.Ordinal)
            )
            .GetArguments()
            .OfType<IAsyncBasicConsumer>()
            .Single();
    }

    [Fact]
    public async Task should_map_each_bound_routing_key_to_its_message_name_when_subscribing()
    {
        await using var client = _CreateClient("orders.created", lane: MessageLane.Queue);

        await client.SubscribeAsync(["orders.created"], AbortToken);

        client
            .ArrivalNames.Should()
            .BeEquivalentTo(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [RabbitMqPhysicalAddress.RoutingKey(MessageLane.Queue, "orders.created")] = "orders.created",
                }
            );
    }

    [Fact]
    public async Task should_map_each_bound_routing_key_to_its_message_name_when_every_instance_subscribes()
    {
        _UseOwnedConnectionWithServerNamedQueue();
        await using var client = _CreateEveryInstanceClient();

        await client.SubscribeAsync(["orders.created", "orders.cancelled"], AbortToken);

        client
            .ArrivalNames.Should()
            .BeEquivalentTo(
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["bus.orders.created"] = "orders.created",
                    ["bus.orders.cancelled"] = "orders.cancelled",
                }
            );
    }

    [Fact]
    public void should_refuse_every_instance_client_on_the_queue_lane()
    {
        var act = () =>
            _CreateClient("orders.created", lane: MessageLane.Queue, kind: ConsumerSubscriptionKind.EveryInstance);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task should_declare_shared_queue_as_durable_with_default_options()
    {
        await using var client = _CreateClient();

        await client.ConnectAsync(AbortToken);

        var declared = _SingleQueueDeclareCall();
        declared.Queue.Should().Be("bus.test-group");
        declared.Durable.Should().BeTrue();
        declared.Exclusive.Should().BeFalse();
        declared.AutoDelete.Should().BeFalse();
        declared.Passive.Should().BeFalse();
        declared.NoWait.Should().BeFalse();
        declared.Arguments.Should().ContainKey("x-message-ttl");
    }

    [Fact]
    public async Task should_declare_queue_with_custom_ttl()
    {
        await using var client = _CreateClient(
            options: _CreateOptions(args => args.MessageLifetime = TimeSpan.FromHours(1))
        );

        await client.ConnectAsync(AbortToken);

        _SingleQueueDeclareCall().Arguments.Should().Contain("x-message-ttl", 3600000);
    }

    [Theory]
    [InlineData("lazy", null, "x-queue-mode", "lazy")]
    [InlineData(null, "quorum", "x-queue-type", "quorum")]
    public async Task should_declare_queue_with_configured_queue_argument(
        string? queueMode,
        string? queueType,
        string expectedKey,
        string expectedValue
    )
    {
        var options = _CreateOptions(args =>
        {
            args.QueueMode = queueMode;
            args.QueueType = queueType;
        });
        await using var client = _CreateClient(options: options);

        await client.ConnectAsync(AbortToken);

        _SingleQueueDeclareCall().Arguments.Should().Contain(expectedKey, expectedValue);
    }

    [Fact]
    public async Task should_bind_topics_on_subscribe()
    {
        await using var client = _CreateClient();

        await client.SubscribeAsync(["topic1", "topic2", "topic3"], AbortToken);

        await _AssertQueueBoundAsync("bus.test-group", "test.exchange.bus", "bus.topic1");
        await _AssertQueueBoundAsync("bus.test-group", "test.exchange.bus", "bus.topic2");
        await _AssertQueueBoundAsync("bus.test-group", "test.exchange.bus", "bus.topic3");
    }

    [Fact]
    public async Task should_propagate_exact_token_through_connection_channel_exchange_queue_and_binding()
    {
        await using var client = _CreateClient(lane: MessageLane.Queue);
        using var cts = new CancellationTokenSource();

        await client.SubscribeAsync(["orders.created"], cts.Token);

        await _pool.Received(1).GetConnectionAsync(cts.Token);
        await _connection.Received(1).CreateChannelAsync(Arg.Any<CreateChannelOptions?>(), cts.Token);
        await _channel
            .Received(1)
            .ExchangeDeclareAsync(
                "test.exchange.queue",
                ExchangeType.Direct,
                true,
                false,
                null,
                false,
                false,
                cts.Token
            );
        var declared = _SingleQueueDeclareCall();
        declared.Queue.Should().Be("queue.orders.created");
        declared.Durable.Should().BeTrue();
        declared.Exclusive.Should().BeFalse();
        declared.AutoDelete.Should().BeFalse();
        declared.Passive.Should().BeFalse();
        declared.NoWait.Should().BeFalse();
        declared.CancellationToken.Should().Be(cts.Token);
        await _AssertQueueBoundAsync("queue.orders.created", "test.exchange.queue", "queue.orders.created", cts.Token);
    }

    [Theory]
    [InlineData("workers", "orders.created", MessageLane.Bus, "bus.workers")]
    [InlineData("billing.invoice-projection", "orders.created", MessageLane.Bus, "bus.billing.invoice-projection")]
    [InlineData("workers", "orders.created", MessageLane.Queue, "queue.orders.created")]
    public void should_resolve_queue_name_for_lane(string group, string topic, MessageLane lane, string expected)
    {
        RabbitMqConsumerClient.GetQueueName(group, topic, lane).Should().Be(expected);
    }

    [Fact]
    public async Task should_reuse_existing_channel_on_multiple_connects()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);

        await client.ConnectAsync(AbortToken);
        await client.ConnectAsync(AbortToken);

        await _connection.ReceivedWithAnyArgs(1).CreateChannelAsync(default, AbortToken);
    }

    [Fact]
    public async Task should_create_new_channel_when_closed()
    {
        await using var client = _CreateClient();

        _channel.IsClosed.Returns(false);
        await client.ConnectAsync(AbortToken);
        _channel.IsClosed.Returns(true);
        await client.ConnectAsync(AbortToken);

        await _connection.ReceivedWithAnyArgs(2).CreateChannelAsync(default, AbortToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_rethrow_queue_declare_timeout_and_log_when_callback_is_attached(bool attachLogCallback)
    {
        var logInvoked = false;
        await using var client = _CreateClient();

        if (attachLogCallback)
        {
            client.OnLogCallback = args =>
            {
                logInvoked = true;
                args.LogType.Should().Be(MqLogType.ConsumerShutdown);
                args.Reason.Should().Contain(nameof(IChannel.QueueDeclareAsync));
            };
        }

        _channel
            .QueueDeclareAsync(string.Empty, false, false, false, null, false, false, AbortToken)
            .ReturnsForAnyArgs<Task<QueueDeclareOk>>(_ => throw new TimeoutException("Queue declare timeout"));

        var act = async () => await client.ConnectAsync(AbortToken);

        await act.Should().ThrowExactlyAsync<TimeoutException>().WithMessage("Queue declare timeout");
        logInvoked.Should().Be(attachLogCallback);
    }

    [Fact]
    public async Task should_release_connect_semaphore_when_channel_setup_throws()
    {
        var firstChannel = Substitute.For<IChannel>();
        var secondChannel = Substitute.For<IChannel>();
        _connection.CreateChannelAsync(default, AbortToken).ReturnsForAnyArgs(firstChannel, secondChannel);
        firstChannel
            .ExchangeDeclareAsync(string.Empty, string.Empty, false, false, null, false, false, AbortToken)
            .ReturnsForAnyArgs(_ => throw new InvalidOperationException("exchange declare failed"));

        await using var client = _CreateClient();

        await client.Invoking(x => x.ConnectAsync(AbortToken)).Should().ThrowAsync<InvalidOperationException>();
        await client.ConnectAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(1), AbortToken);

        await _connection.ReceivedWithAnyArgs(2).CreateChannelAsync(default, AbortToken);
        await firstChannel.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task should_throw_when_subscribing_with_null_topics()
    {
        await using var client = _CreateClient();

        var act = async () => await client.SubscribeAsync(null!, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_dispose_channel_and_semaphore()
    {
        await using var client = _CreateClient();
        await client.ConnectAsync(AbortToken);

        await client.DisposeAsync();

        // Calling dispose again should be idempotent and not throw.
        await client.DisposeAsync();
    }

    // -------------------------------------------------------------------------
    // PauseAsync / ResumeAsync
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("before_listening")]
    [InlineData("when_already_paused")]
    [InlineData("after_disposal")]
    public async Task pause_async_is_noop_without_an_active_consumer(string scenario)
    {
        await using var client = _CreateClient();

        switch (scenario)
        {
            case "before_listening":
                await client.ConnectAsync(AbortToken);
                break;
            case "when_already_paused":
                await client.ConnectAsync(AbortToken);
                await client.PauseAsync(AbortToken);
                _channel.ClearReceivedCalls();
                break;
            case "after_disposal":
                await client.DisposeAsync();
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        await client.PauseAsync(AbortToken);

        _HasChannelCall(nameof(IChannel.BasicCancelAsync)).Should().BeFalse();
    }

    [Theory]
    [InlineData("when_not_paused")]
    [InlineData("when_already_resumed")]
    [InlineData("after_disposal")]
    [InlineData("when_paused_before_listening")]
    public async Task resume_async_is_noop_without_a_paused_consumer(string scenario)
    {
        await using var client = _CreateClient();

        switch (scenario)
        {
            case "when_not_paused":
                break;
            case "when_already_resumed":
                await client.PauseAsync(AbortToken);
                await client.ResumeAsync(AbortToken);
                _channel.ClearReceivedCalls();
                break;
            case "after_disposal":
                await client.DisposeAsync();
                break;
            case "when_paused_before_listening":
                // Pre-pausing before ListeningAsync builds the consumer must not register a null consumer on Resume.
                await client.ConnectAsync(AbortToken);
                await client.PauseAsync(AbortToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }

        await client.ResumeAsync(AbortToken);

        _HasChannelCall(nameof(IChannel.BasicConsumeAsync)).Should().BeFalse();
    }

    [Fact]
    public async Task should_re_register_consumers_when_resumed_after_listening_started()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);

        await _WhileListeningAsync(client, async () =>
        {
            _CountBasicConsumeCalls().Should().Be(1);

            await client.PauseAsync(AbortToken);
            await client.ResumeAsync(AbortToken);

            // The consumer built by ListeningAsync is registered again after the cancel.
            _HasChannelCall(nameof(IChannel.BasicCancelAsync)).Should().BeTrue();
            _CountBasicConsumeCalls().Should().Be(2);
        });
    }

    [Fact]
    public async Task should_wait_for_resume_when_listening_async_group_is_paused_before_startup()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);

        using var cts = new CancellationTokenSource();
        await client.PauseAsync(AbortToken);

        var listeningTask = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        try
        {
            // The channel fakes complete at once, so ListeningAsync has run up to its pause gate:
            // prefetch is set and, being gated, BasicConsumeAsync has not run yet.
            _HasChannelCall(nameof(IChannel.BasicQosAsync)).Should().BeTrue();
            _HasChannelCall(nameof(IChannel.BasicConsumeAsync)).Should().BeFalse();

            await client.ResumeAsync(AbortToken);
            await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            _CountBasicConsumeCalls().Should().Be(1, "the resumed startup registers exactly once");
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask; // Should complete gracefully — no OperationCanceledException
        }
    }

    [Fact]
    public async Task should_complete_readiness_while_paused_at_startup_and_start_consuming_on_resume()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);

        using var cts = new CancellationTokenSource();
        await client.PauseAsync(AbortToken);

        var listeningTask = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        try
        {
            // Readiness must complete immediately while paused so startup/restarts never deadlock behind an open circuit.
            await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            _CountBasicConsumeCalls().Should().Be(0);

            await client.ResumeAsync(AbortToken);
            _CountBasicConsumeCalls().Should().Be(1);
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask;
        }
    }

    [Fact]
    public async Task should_not_start_consuming_or_throw_object_disposed_when_shutdown_runs_while_paused()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);
        await client.PauseAsync(AbortToken);

        using var cts = new CancellationTokenSource();
        var listeningTask = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // Shutdown releases the pause gate without cancelling cts first.
        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);
        await listeningTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        _CountBasicConsumeCalls().Should().Be(0);
    }

    [Fact]
    public async Task should_not_throw_object_disposed_when_shutdown_runs_while_pause_is_in_flight()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);
        _ConfigureBasicConsume("tag-1");

        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _channel
            .BasicCancelAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                cancelStarted.TrySetResult();
                await allowCancel.Task;
            });

        await _WhileListeningAsync(client, async () =>
        {
            var pauseTask = client.PauseAsync(AbortToken).AsTask();
            await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

            var shutdownTask = client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
            allowCancel.SetResult();

            await pauseTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            await shutdownTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        });
    }

    [Fact]
    public async Task should_not_start_consuming_when_pause_wins_after_startup_gate()
    {
        var beforeStartLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStartLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startDeferred = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var client = _CreateClient(lifecycleCheckpointAsync: async checkpoint =>
        {
            if (checkpoint == RabbitMqConsumerLifecycleCheckpoint.BeforeStartLock)
            {
                beforeStartLock.TrySetResult();
                await allowStartLock.Task.Bounded();
            }
            else
            {
                startDeferred.TrySetResult();
            }
        });
        _channel.IsClosed.Returns(false);
        _ConfigureBasicConsume("consumer-tag");
        using var cts = new CancellationTokenSource();

        var listeningTask = client.ListeningAsync(TimeSpan.Zero, cts.Token).AsTask();

        try
        {
            await beforeStartLock.Task.Bounded();

            // ListeningAsync has passed the outer gate, but PauseAsync wins the lifecycle lock.
            await client.PauseAsync(AbortToken);
            allowStartLock.TrySetResult();
            await startDeferred.Task.Bounded();

            _CountBasicConsumeCalls().Should().Be(0);

            await client.ResumeAsync(AbortToken);
            await client.WaitUntilReadyAsync(AbortToken);
            _CountBasicConsumeCalls().Should().Be(1);
        }
        finally
        {
            allowStartLock.TrySetResult();
            await client.ResumeAsync(AbortToken);
            await cts.CancelAsync();
            await listeningTask;
        }
    }

    [Fact]
    public async Task should_finish_pause_after_gate_transition_when_caller_is_cancelled()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);
        _ConfigureBasicConsume("consumer-tag");

        await _WhileListeningAsync(client, async () =>
        {
            var cancellationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var brokerCancellationToken = new TaskCompletionSource<CancellationToken>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            _channel
                .BasicCancelAsync(string.Empty, false, AbortToken)
                .ReturnsForAnyArgs(callInfo =>
                {
                    brokerCancellationToken.TrySetResult(callInfo.ArgAt<CancellationToken>(2));
                    cancellationStarted.TrySetResult();
                    return allowCancellation.Task;
                });
            using var pauseCts = new CancellationTokenSource();

            var pauseTask = client.PauseAsync(pauseCts.Token).AsTask();
            await cancellationStarted.Task.Bounded();
            await pauseCts.CancelAsync();
            allowCancellation.TrySetResult();
            await pauseTask;

            (await brokerCancellationToken.Task.Bounded()).Should().Be(CancellationToken.None);
            await client.ResumeAsync(AbortToken);
            _CountBasicConsumeCalls().Should().Be(2);
        });
    }

    [Fact]
    public async Task should_restore_resumed_state_when_broker_cancellation_fails()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);
        _ConfigureBasicConsume("consumer-tag");

        await _WhileListeningAsync(client, async () =>
        {
            _channel
                .BasicCancelAsync(string.Empty, false, AbortToken)
                .ReturnsForAnyArgs(_ => Task.FromException(new InvalidOperationException("cancel failed")));

            var act = async () => await client.PauseAsync(AbortToken);

            await act.Should().ThrowAsync<InvalidOperationException>();
            await client.ResumeAsync(AbortToken);
            _CountBasicConsumeCalls().Should().Be(1, "failed pause restores the prior resumed registration");
        });
    }

    [Fact]
    public async Task should_remain_paused_when_broker_registration_fails_during_resume()
    {
        await using var client = _CreateClient();
        _channel.IsClosed.Returns(false);
        _ConfigureBasicConsume("consumer-tag");

        await _WhileListeningAsync(client, async () =>
        {
            await client.PauseAsync(AbortToken);
            _channel
                .BasicConsumeAsync(string.Empty, false, string.Empty, false, false, null, default!, AbortToken)
                .ReturnsForAnyArgs(_ => Task.FromException<string>(new InvalidOperationException("consume failed")));

            var act = async () => await client.ResumeAsync(AbortToken);

            await act.Should().ThrowAsync<InvalidOperationException>();

            _ConfigureBasicConsume("resumed-tag");
            await client.ResumeAsync(AbortToken);
            _CountBasicConsumeCalls().Should().Be(3, "the failed resume leaves the gate available for retry");
        });
    }

    [Fact]
    public async Task should_ack_running_handler_before_closing_channel_on_shutdown()
    {
        _channel.IsOpen.Returns(true);
        _channel.IsClosed.Returns(false);
        await using var client = _CreateClient(concurrency: 2);
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.AttachCallbacks(
            async (_, sender) =>
            {
                handlerStarted.TrySetResult();
                await releaseHandler.Task.Bounded();
                await client.CommitAsync(sender, AbortToken);
            },
            _ => { }
        );
        using var cts = new CancellationTokenSource();
        var listeningTask = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        var consumer = _GetRegisteredConsumer<RabbitMqBasicConsumer>();

        await consumer.HandleBasicDeliverAsync(
            "consumerTag",
            42ul,
            false,
            "exchange",
            "bus.orders",
            _CreateDeliveryProperties(),
            "body"u8.ToArray(),
            AbortToken
        );
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();
        await listeningTask;

        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();

        // The channel stays open while the handler runs, and its ack lands before the channel closes.
        shutdown.IsCompleted.Should().BeFalse();
        _channel.DidNotReceive().Dispose();

        releaseHandler.TrySetResult();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        Received.InOrder(() =>
        {
            _ = _channel.BasicAckAsync(42ul, false, Arg.Any<CancellationToken>());
            _channel.Dispose();
        });
    }

    [Fact]
    public async Task should_return_within_the_timeout_and_close_in_the_background_when_the_channel_close_blocks()
    {
        using var brokerAnswered = new ManualResetEventSlim();
        var channelClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _channel
            .When(channel => channel.Dispose())
            .Do(_ =>
            {
                brokerAnswered.Wait(AbortToken);
                channelClosed.TrySetResult();
            });
        var logs = new ConcurrentQueue<LogMessageEventArgs>();
        await using var client = _CreateClient();
        client.AttachCallbacks((_, _) => Task.CompletedTask, logs.Enqueue);
        await client.ConnectAsync(AbortToken);

        // Off the test's thread, because an unbounded close blocks its caller.
        var shutdown = Task.Run(
            () => client.ShutdownAsync(TimeSpan.FromMilliseconds(50), AbortToken).AsTask(),
            AbortToken
        );

        try
        {
            await shutdown.Bounded();
            logs.Should().ContainSingle(x => x.Reason!.Contains("did not confirm", StringComparison.Ordinal));
        }
        finally
        {
            brokerAnswered.Set();
        }

        await channelClosed.Task.Bounded();
    }

    [Fact]
    public async Task should_report_a_close_that_fails_after_the_shutdown_stopped_waiting()
    {
        // given
        using var brokerAnswered = new ManualResetEventSlim();
        _channel
            .When(channel => channel.Dispose())
            .Do(_ =>
            {
                brokerAnswered.Wait(AbortToken);
                throw new InvalidOperationException("the broker's own failure");
            });
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient();
        client.AttachCallbacks(
            (_, _) => Task.CompletedTask,
            log =>
            {
                if (log.Reason!.Contains("after shutdown stopped waiting", StringComparison.Ordinal))
                {
                    reported.TrySetResult(log.Reason);
                }
            }
        );
        await client.ConnectAsync(AbortToken);

        // when: no time is left for the close, which then fails in the background
        await client.ShutdownAsync(TimeSpan.Zero, AbortToken);
        brokerAnswered.Set();

        // then
        (await reported.Task.Bounded()).Should().Contain("the broker's own failure");
    }

    [Fact]
    public async Task should_not_report_an_incomplete_close_when_the_client_never_connected()
    {
        var logs = new ConcurrentQueue<LogMessageEventArgs>();
        await using var client = _CreateClient();
        client.AttachCallbacks((_, _) => Task.CompletedTask, logs.Enqueue);

        await client.ShutdownAsync(TimeSpan.Zero, AbortToken);

        logs.Should().BeEmpty();
    }

    [Fact]
    public async Task should_bound_the_shutdown_drain_by_the_backoff_clock_when_the_app_clock_is_frozen()
    {
        // given: a handler that never finishes, on a host whose app clock nobody advances
        _channel.IsOpen.Returns(true);
        _channel.IsClosed.Returns(false);
        var backoffClock = new TimerSignalingFakeTimeProvider(DateTimeOffset.UnixEpoch);
        await using var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeTimeProvider())
            .AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, backoffClock)
            .BuildServiceProvider();
        await using var client = _CreateClient(concurrency: 2, serviceProvider: services);
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.AttachCallbacks(
            async (_, _) =>
            {
                handlerStarted.TrySetResult();
                await releaseHandler.Task;
            },
            _ => { }
        );
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        await client.WaitUntilReadyAsync(AbortToken).Bounded();
        var consumer = _GetRegisteredConsumer<RabbitMqBasicConsumer>();
        await consumer.HandleBasicDeliverAsync(
            "consumerTag",
            42ul,
            false,
            "exchange",
            "bus.orders",
            _CreateDeliveryProperties(),
            "body"u8.ToArray(),
            AbortToken
        );
        await handlerStarted.Task.Bounded();
        await cts.CancelAsync();
        await listening;

        // when: only the back-off clock moves
        var timeout = TimeSpan.FromSeconds(5);
        var budgetArmed = backoffClock.WatchForTimer(timeout);
        var shutdown = client.ShutdownAsync(timeout, AbortToken).AsTask();
        await budgetArmed.Bounded();
        var completedInsideTheBudget = shutdown.IsCompleted;
        backoffClock.Advance(timeout);

        // then
        try
        {
            await shutdown.Bounded();
        }
        finally
        {
            releaseHandler.TrySetResult();
        }

        completedInsideTheBudget.Should().BeFalse("the handler still runs inside the shutdown budget");
    }

    [Theory]
    [InlineData(MessageLane.Queue)]
    [InlineData(MessageLane.Bus)]
    public async Task should_declare_nothing_when_a_registered_subscription_connects_and_subscribes(MessageLane lane)
    {
        await using var client = _CreateClient(provisionsTopology: false, lane: lane);

        await client.SubscribeAsync(["orders.created"], AbortToken);

        // The host's topology warm-up checks the shared objects once; a client makes no round trip for them.
        _channel
            .ReceivedCalls()
            .Select(call => call.GetMethodInfo().Name)
            .Should()
            .NotContain([
                nameof(IChannel.ExchangeDeclarePassiveAsync),
                nameof(IChannel.QueueDeclarePassiveAsync),
                nameof(IChannel.ExchangeDeclareAsync),
                nameof(IChannel.QueueDeclareAsync),
                nameof(IChannel.QueueBindAsync),
            ]);
        client.QueueNames.Should().NotBeEmpty("the client still consumes the queues it would have declared");
    }

    [Fact]
    public async Task should_fail_listening_naming_resources_setup_when_a_registered_queue_is_missing()
    {
        await using var client = _CreateClient(provisionsTopology: false, lane: MessageLane.Queue);
        var refused = false;
        _channel.IsClosed.Returns(_ => refused);
        _channel
            .BasicConsumeAsync(string.Empty, false, string.Empty, false, false, null, default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                // The broker answers a consume on a missing queue by closing the channel.
                refused = true;

                return Task.FromException<string>(
                    new OperationInterruptedException(
                        new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND - no queue")
                    )
                );
            });
        await client.SubscribeAsync(["orders.created"], AbortToken);

        var listening = () => client.ListeningAsync(TimeSpan.Zero, AbortToken).AsTask();

        await listening
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage("RabbitMQ queue 'queue.orders.created' does not exist. Run 'resources provision'*");
        await FluentActions
            .Awaiting(() => client.WaitUntilReadyAsync(AbortToken).AsTask())
            .Should()
            .ThrowAsync<ResourceProvisioningException>();
        _HasChannelCall(nameof(IChannel.BasicCancelAsync))
            .Should()
            .BeFalse("the closed channel took its consumers with it");
    }

    private RabbitMqConsumerClient _CreateClient(
        string subscriptionName = "test-group",
        byte concurrency = 1,
        IOptions<RabbitMqMessagingOptions>? options = null,
        bool provisionsTopology = true,
        RabbitMqConsumerConfig? consumerConfig = null,
        MessageLane lane = MessageLane.Bus,
        Func<RabbitMqConsumerLifecycleCheckpoint, ValueTask>? lifecycleCheckpointAsync = null,
        ConsumerSubscriptionKind kind = ConsumerSubscriptionKind.Competing,
        IServiceProvider? serviceProvider = null
    ) =>
        new(
            subscriptionName,
            concurrency,
            _pool,
            options ?? _options,
            serviceProvider ?? _serviceProvider,
            provisionsTopology,
            consumerConfig,
            lane,
            lifecycleCheckpointAsync,
            kind
        );

    private RabbitMqConsumerClient _CreateEveryInstanceClient(IOptions<RabbitMqMessagingOptions>? options = null) =>
        _CreateClient("billing.cache", options: options, kind: ConsumerSubscriptionKind.EveryInstance);

    private static IOptions<RabbitMqMessagingOptions> _CreateOptions(
        Action<RabbitMqMessagingOptions.QueueArgumentsOptions>? configureQueueArguments = null
    )
    {
        var options = new RabbitMqMessagingOptions
        {
            HostName = "localhost",
            Port = 5672,
            UserName = "test_user",
            Password = "test_pass",
        };
        configureQueueArguments?.Invoke(options.QueueArguments);
        return Options.Create(options);
    }

    private IConnection _UseOwnedConnectionWithServerNamedQueue()
    {
        var ownedConnection = Substitute.For<IConnection>();
        ownedConnection.CreateChannelAsync(default, AbortToken).ReturnsForAnyArgs(_channel);
        _pool.CreateNonRecoveringConnectionAsync(AbortToken).ReturnsForAnyArgs(ownedConnection);
        _channel.IsClosed.Returns(false);
        _channel
            .QueueDeclareAsync(string.Empty, false, false, false, null, false, false, AbortToken)
            .ReturnsForAnyArgs(new QueueDeclareOk("amq.gen-every", 0, 0));
        return ownedConnection;
    }

    private (
        string Queue,
        bool Durable,
        bool Exclusive,
        bool AutoDelete,
        IDictionary<string, object?> Arguments,
        bool Passive,
        bool NoWait,
        CancellationToken CancellationToken
    ) _SingleQueueDeclareCall()
    {
        var args = _channel
            .ReceivedCalls()
            .Should()
            .ContainSingle(c =>
                string.Equals(c.GetMethodInfo().Name, nameof(IChannel.QueueDeclareAsync), StringComparison.Ordinal)
            )
            .Subject.GetArguments();

        return (
            (string)args[0]!,
            (bool)args[1]!,
            (bool)args[2]!,
            (bool)args[3]!,
            args[4].Should().BeAssignableTo<IDictionary<string, object?>>().Subject,
            (bool)args[5]!,
            (bool)args[6]!,
            (CancellationToken)args[7]!
        );
    }

    private Task _AssertQueueBoundAsync(
        string queue,
        string exchange,
        string routingKey,
        CancellationToken? cancellationToken = null
    ) =>
        _channel
            .Received(1)
            .QueueBindAsync(
                queue,
                exchange,
                routingKey,
                null,
                false,
                cancellationToken ?? Arg.Any<CancellationToken>()
            );

    private void _ConfigureBasicConsume(string consumerTag) =>
        _channel
            .BasicConsumeAsync(string.Empty, false, string.Empty, false, false, null, default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(consumerTag));

    private int _CountChannelCalls(string methodName) =>
        _channel
            .ReceivedCalls()
            .Count(c => string.Equals(c.GetMethodInfo().Name, methodName, StringComparison.Ordinal));

    private bool _HasChannelCall(string methodName) => _CountChannelCalls(methodName) > 0;

    private int _CountBasicConsumeCalls() => _CountChannelCalls(nameof(IChannel.BasicConsumeAsync));

    private T _GetRegisteredConsumer<T>()
        where T : IAsyncBasicConsumer =>
        _channel
            .ReceivedCalls()
            .Where(c =>
                string.Equals(c.GetMethodInfo().Name, nameof(IChannel.BasicConsumeAsync), StringComparison.Ordinal)
            )
            .SelectMany(c => c.GetArguments())
            .OfType<T>()
            .Single();

    private static async Task _WhileListeningAsync(RabbitMqConsumerClient client, Func<Task> action)
    {
        using var cts = new CancellationTokenSource();
        var listeningTask = client.ListeningAsync(TimeSpan.Zero, cts.Token).AsTask();

        try
        {
            await client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
            await action();
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask;
        }
    }

    private static IReadOnlyBasicProperties _CreateDeliveryProperties()
    {
        var properties = Substitute.For<IReadOnlyBasicProperties>();
        properties.Headers.Returns(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [Headless.Messaging.Headers.MessageId] = "msg-1"u8.ToArray(),
                [Headless.Messaging.Headers.MessageName] = "orders"u8.ToArray(),
            }
        );
        return properties;
    }
}
