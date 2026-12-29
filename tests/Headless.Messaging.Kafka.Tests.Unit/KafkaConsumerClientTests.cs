// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class KafkaConsumerClientTests : TestBase
{
    private readonly IOptions<KafkaMessagingOptions> _options = Options.Create(
        new KafkaMessagingOptions { Servers = "localhost:9092" }
    );

    private readonly IServiceProvider _serviceProvider = new ServiceCollection().BuildServiceProvider();

    private KafkaConsumerClient _CreateClient(
        string subscriptionName = "test-group",
        byte concurrency = 1,
        IOptions<KafkaMessagingOptions>? options = null,
        IServiceProvider? serviceProvider = null,
        KafkaConsumerConfig? consumerConfig = null,
        IConsumer<string, byte[]>? consumer = null,
        Func<ConsumerConfig, IConsumer<string, byte[]>>? consumerFactory = null,
        Func<AdminClientConfig, IAdminClient>? adminClientFactory = null,
        bool provisionsTopology = false
    )
    {
        return new KafkaConsumerClient(
            subscriptionName,
            concurrency,
            options ?? _options,
            serviceProvider ?? _serviceProvider,
            consumerConfig,
            consumerFactory ?? (consumer is null ? null : _ => consumer),
            adminClientFactory,
            provisionsTopology
        );
    }

    private static IConsumer<string, byte[]> _CreateConsumerYielding(
        IdlePollGate? gate,
        params ConsumeResult<string, byte[]>[] results
    )
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var index = -1;
        consumer
            .Consume(default(TimeSpan))
            .ReturnsForAnyArgs(_ =>
            {
                var next = Interlocked.Increment(ref index);
                return next < results.Length ? results[next] : gate?.Idle()!;
            });

        return consumer;
    }

    private static (
        ConcurrentQueue<long> Offsets,
        ConcurrentDictionary<long, TaskCompletionSource> Signals,
        Task FirstStored
    ) _TrackStoredOffsets(IConsumer<string, byte[]> consumer)
    {
        var committedOffsets = new ConcurrentQueue<long>();
        var stored = new ConcurrentDictionary<long, TaskCompletionSource>();
        var firstStored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        consumer
            .WhenForAnyArgs(c => c.StoreOffset(default(TopicPartitionOffset)!))
            .Do(call =>
            {
                var offset = call.Arg<TopicPartitionOffset>().Offset.Value;
                committedOffsets.Enqueue(offset);
                _StoredSignal(stored, offset).TrySetResult();
                firstStored.TrySetResult();
            });

        return (committedOffsets, stored, firstStored.Task);
    }

    private ListeningScope _StartListening(
        KafkaConsumerClient client,
        IdlePollGate? gate = null,
        Action? onDispose = null,
        bool ignoreFaultOnDispose = false,
        CancellationToken? cancellationToken = null
    )
    {
        client.OnLogCallback ??= _ => { };
        return new ListeningScope(client, gate, onDispose, ignoreFaultOnDispose, cancellationToken ?? AbortToken);
    }

    [Fact]
    public async Task should_have_correct_broker_address()
    {
        await using var client = _CreateClient();

        client.BrokerAddress.Name.Should().Be("kafka");
        client.BrokerAddress.Endpoint.Should().Be("localhost:9092");
    }

    [Fact]
    public async Task should_sanitize_broker_address_when_credentials_are_present()
    {
        var credentialedOptions = Options.Create(new KafkaMessagingOptions { Servers = "user:secret@broker:9092" });
        await using var client = _CreateClient(options: credentialedOptions);

        client.BrokerAddress.Name.Should().Be("kafka");
        client.BrokerAddress.Endpoint.Should().Be("broker:9092");
    }

    [Fact]
    public async Task should_throw_when_subscribing_with_null_topics()
    {
        await using var client = _CreateClient();

        var act = async () => await client.SubscribeAsync(null!, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_exit_subscribe_cleanly_without_throwing_when_client_is_already_shut_down()
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var factoryCalls = 0;
        await using var client = _CreateClient(consumerFactory: _ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return consumer;
        });
        await client.ShutdownAsync(TimeSpan.FromSeconds(1), AbortToken);

        await client.SubscribeAsync(["orders.created"], AbortToken);

        factoryCalls.Should().Be(0);
        consumer.DidNotReceive().Subscribe(Arg.Any<IEnumerable<string>>());
    }

    [Fact]
    public async Task should_serialize_subscribe_with_concurrent_shutdown_so_close_waits_for_subscribe()
    {
        var subscribeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSubscribe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeCalledDuringSubscribe = false;
        var insideSubscribe = 0;

        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        consumer
            .When(c => c.Subscribe(Arg.Any<IEnumerable<string>>()))
            .Do(_ =>
            {
                Volatile.Write(ref insideSubscribe, 1);
                subscribeEntered.TrySetResult();
                releaseSubscribe.Task.GetAwaiter().GetResult();
                Volatile.Write(ref insideSubscribe, 0);
            });
        consumer
            .When(c => c.Close())
            .Do(_ =>
            {
                if (Volatile.Read(ref insideSubscribe) != 0)
                {
                    closeCalledDuringSubscribe = true;
                }
            });

        await using var client = _CreateClient(consumer: consumer);
        var subscribeTask = Task.Run(() => client.SubscribeAsync(["orders.created"], AbortToken).AsTask(), AbortToken);
        await subscribeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        var shutdownTask = Task.Run(
            () => client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask(),
            AbortToken
        );
        await Task.Run(static () => { }, AbortToken);

        releaseSubscribe.TrySetResult();
        await Task.WhenAll(subscribeTask, shutdownTask).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        closeCalledDuringSubscribe.Should().BeFalse();
        consumer.Received(1).Subscribe(Arg.Any<IEnumerable<string>>());
        consumer.Received(1).Close();
    }

    [Fact]
    public async Task should_throw_when_fetching_null_topics()
    {
        await using var client = _CreateClient();

        var act = async () => _ = await client.FetchMessageNamesAsync(null!, AbortToken);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_return_topics_when_fetch_message_names_async()
    {
        var options = Options.Create(
            new KafkaMessagingOptions
            {
                Servers = "localhost:9092",
                MainConfig = { ["allow.auto.create.topics"] = "false" },
            }
        );
        await using var client = _CreateClient(options: options);
        client.OnLogCallback = _ => { }; // Set callback to avoid null ref

        var result = await client.FetchMessageNamesAsync(["topic1", "topic2"], AbortToken);

        result.Should().HaveCount(2);
        result.Should().Contain("topic1");
        result.Should().Contain("topic2");
    }

    [Fact]
    public async Task should_log_topic_creation_failure_when_no_log_callback_is_attached()
    {
        var adminClient = Substitute.For<IAdminClient>();
        adminClient
            .CreateTopicsAsync(default!, default)
            .ReturnsForAnyArgs(Task.FromException(new KafkaException(ErrorCode.BrokerNotAvailable)));
        using var logs = new RecordingLoggerProvider();
        await using var serviceProvider = new ServiceCollection()
            .AddSingleton(logs.CreateLogger<KafkaConsumerClient>())
            .BuildServiceProvider();

        await using var client = _CreateClient(
            serviceProvider: serviceProvider,
            adminClientFactory: _ => adminClient,
            provisionsTopology: true
        );

        var result = await client.FetchMessageNamesAsync(["orders.created"], AbortToken);

        result.Should().ContainSingle().Which.Should().Be("orders.created");
        logs.Entries.Should()
            .ContainSingle()
            .Which.Should()
            .Match<RecordedLogEntry>(e =>
                e.Level == LogLevel.Warning && e.Message.Contains(nameof(KafkaException), StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_create_the_topics_of_a_runtime_subscription()
    {
        var adminClient = Substitute.For<IAdminClient>();
        adminClient.CreateTopicsAsync(default!, default).ReturnsForAnyArgs(Task.CompletedTask);

        await using IConsumerClient client = _CreateClient(
            adminClientFactory: _ => adminClient,
            provisionsTopology: true
        );

        var result = await client.FetchMessageNamesAsync(["orders.created", "orders.updated"], AbortToken);

        result.Should().Equal("orders.created", "orders.updated");
        await adminClient
            .Received(1)
            .CreateTopicsAsync(
                Arg.Is<IEnumerable<TopicSpecification>>(specs =>
                    specs
                        .Select(x => x.Name)
                        .SequenceEqual(new[] { "orders.created", "orders.updated" }, StringComparer.Ordinal)
                ),
                Arg.Any<CreateTopicsOptions>()
            );
    }

    [Fact]
    public async Task should_create_no_topic_when_the_deployment_provisions_the_subscription()
    {
        var adminClient = Substitute.For<IAdminClient>();
        var adminClients = 0;
        await using var client = _CreateClient(adminClientFactory: _ =>
        {
            adminClients++;
            return adminClient;
        });

        var result = await client.FetchMessageNamesAsync(["orders.created"], AbortToken);

        result.Should().Equal("orders.created");
        adminClients
            .Should()
            .Be(0, "resources provision creates the topic, so starting the consumer opens no admin client");
    }

    [Fact]
    public void should_leave_broker_topic_auto_creation_off_unless_main_config_sets_it()
    {
        var defaults = new KafkaMessagingOptions { Servers = "localhost:9092" };
        var explicitOn = new KafkaMessagingOptions
        {
            Servers = "localhost:9092",
            MainConfig = { ["allow.auto.create.topics"] = "true" },
        };

        var defaultConfig = KafkaConsumerClient.BuildConfig(defaults, "orders", consumerConfig: null);
        var explicitConfig = KafkaConsumerClient.BuildConfig(explicitOn, "orders", consumerConfig: null);

        defaultConfig.AllowAutoCreateTopics.Should().BeFalse();
        explicitConfig.AllowAutoCreateTopics.Should().BeTrue();
    }

    [Fact]
    public async Task should_seek_failed_offset_when_reject_async()
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        await using var client = _CreateClient(consumer: consumer);
        client.Connect();
        var consumeResult = _CreateConsumeResult(17, partition: 2, value: [1]);

        await client.RejectAsync(consumeResult, AbortToken);

        consumer.Received(1).Seek(consumeResult.TopicPartitionOffset);
    }

    [Fact]
    public async Task should_ignore_offset_after_partition_is_revoked_when_commit_async()
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        await using var client = _CreateClient(consumer: consumer);
        client.Connect();
        var consumeResult = _CreateConsumeResult(17);
        client.PartitionsAssigned([consumeResult.TopicPartition]);

        client.PartitionsRevoked([consumeResult.TopicPartitionOffset]);
        await client.CommitAsync(consumeResult, AbortToken);

        consumer.DidNotReceiveWithAnyArgs().StoreOffset(default(TopicPartitionOffset)!);
    }

    [Fact]
    public async Task should_ignore_offset_after_partition_is_lost_when_reject_async()
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        await using var client = _CreateClient(consumer: consumer);
        client.Connect();
        var consumeResult = _CreateConsumeResult(17);
        client.PartitionsAssigned([consumeResult.TopicPartition]);

        client.PartitionsLost([consumeResult.TopicPartitionOffset]);
        await client.RejectAsync(consumeResult, AbortToken);

        consumer.DidNotReceiveWithAnyArgs().Seek(default!);
    }

    [Fact]
    public async Task should_apply_consumer_isolation_level_config_when_connect()
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        ConsumerConfig? capturedConfig = null;
        await using var client = _CreateClient(
            consumerConfig: new KafkaConsumerConfig(IsolationLevel.ReadCommitted),
            consumerFactory: config =>
            {
                capturedConfig = config;
                return consumer;
            }
        );

        client.Connect();

        capturedConfig!.IsolationLevel.Should().Be(IsolationLevel.ReadCommitted);
    }

    [Fact]
    public void should_let_per_consumer_isolation_level_override_main_config()
    {
        var options = new KafkaMessagingOptions
        {
            Servers = "localhost:9092",
            MainConfig = { ["isolation.level"] = "read_uncommitted" },
        };

        var config = KafkaConsumerClient.BuildConfig(
            options,
            "orders",
            new KafkaConsumerConfig(IsolationLevel.ReadCommitted)
        );

        config.IsolationLevel.Should().Be(IsolationLevel.ReadCommitted);
    }

    [Fact]
    public void should_strip_producer_dotnet_keys_when_building_real_consumer()
    {
        var options = new KafkaMessagingOptions
        {
            Servers = "invalid-host:9092",
            MainConfig =
            {
                ["dotnet.producer.enable.delivery.reports"] = "true",
                ["dotnet.consumer.consume.result.fields"] = "all",
                ["socket.timeout.ms"] = "100",
            },
        };

        var config = KafkaConsumerClient.BuildConfig(options, "orders", consumerConfig: null);
        using var consumer = new ConsumerBuilder<string, byte[]>(config).Build();

        consumer.Should().NotBeNull();
    }

    [Fact]
    public async Task should_use_queue_message_name_as_the_same_consumer_group_on_every_host()
    {
        // given — two hosts consuming one Queue message
        var groupIds = new List<string?>();
        Func<ConsumerConfig, IConsumer<string, byte[]>> captureGroup = config =>
        {
            groupIds.Add(config.GroupId);
            return Substitute.For<IConsumer<string, byte[]>>();
        };
        await using var first = _CreateClient("orders.created", consumerFactory: captureGroup);
        await using var second = _CreateClient("orders.created", consumerFactory: captureGroup);

        first.Connect();
        second.Connect();

        groupIds.Should().Equal("orders.created", "orders.created");
    }

    [Fact]
    public void should_derive_legal_stable_group_id_when_subscription_name_is_not_a_legal_topic_name()
    {
        var groupId = KafkaConsumerClient.GroupId("billing ops/orders.created");

        groupId.Should().MatchRegex("^billing-ops-orders\\.created-[0-9a-f]{12}$");
        KafkaConsumerClient.GroupId("billing ops/orders.created").Should().Be(groupId);
    }

    [Fact]
    public async Task should_process_messages_concurrently_when_listening_async_concurrency_is_requested()
    {
        using var gate = new IdlePollGate();
        var consumer = _CreateConsumerYielding(
            gate,
            _CreateConsumeResult(0, value: [1]),
            _CreateConsumeResult(1, value: [2])
        );
        await using var client = _CreateClient(concurrency: 2, consumer: consumer);

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;

        client.OnMessageCallback = async (_, _) =>
        {
            if (Interlocked.Increment(ref callbackCount) == 1)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
                return;
            }

            secondStarted.TrySetResult();
        };

        await using var scope = _StartListening(client, gate, () => releaseFirst.TrySetResult());

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
    }

    [Fact]
    public async Task should_block_in_consume_on_a_dedicated_thread_instead_of_a_thread_pool_thread()
    {
        using var gate = new IdlePollGate();
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeOnPoolThread = new ConcurrentQueue<bool>();
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer
            .Consume(default(TimeSpan))
            .ReturnsForAnyArgs(_ =>
            {
                consumeOnPoolThread.Enqueue(Thread.CurrentThread.IsThreadPoolThread);
                polled.TrySetResult();
                return gate.Idle();
            });

        await using var client = _CreateClient(consumer: consumer);
        await using (var _ = _StartListening(client, gate))
        {
            await polled.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        }

        consumeOnPoolThread.Should().NotBeEmpty().And.OnlyContain(onPool => !onPool);
    }

    [Fact]
    public async Task should_not_commit_past_inflight_lower_offsets_when_commit_async_processing_concurrently()
    {
        using var gate = new IdlePollGate();
        var consumer = _CreateConsumerYielding(
            gate,
            _CreateConsumeResult(100),
            _CreateConsumeResult(101),
            _CreateConsumeResult(102)
        );
        var (committedOffsets, stored, _) = _TrackStoredOffsets(consumer);
        await using var client = _CreateClient(concurrency: 3, consumer: consumer);

        var releaseOffset100 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOffset101 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var highOffsetCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        client.OnMessageCallback = async (message, sender) =>
        {
            switch (BitConverter.ToInt64(message.Body.Span))
            {
                case 100:
                    await releaseOffset100.Task.Bounded().ConfigureAwait(false);
                    await client.CommitAsync(sender).ConfigureAwait(false);
                    break;

                case 101:
                    await releaseOffset101.Task.Bounded().ConfigureAwait(false);
                    await client.CommitAsync(sender).ConfigureAwait(false);
                    break;

                case 102:
                    await client.CommitAsync(sender).ConfigureAwait(false);
                    highOffsetCommitted.TrySetResult();
                    break;
            }
        };

        await using var scope = _StartListening(client, gate, () =>
        {
            releaseOffset100.TrySetResult();
            releaseOffset101.TrySetResult();
        });

        await highOffsetCommitted.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        committedOffsets.Should().BeEmpty("offset 102 cannot commit while 100 and 101 are still in flight");

        releaseOffset100.TrySetResult();
        await _StoredSignal(stored, 101).Task.Bounded();
        committedOffsets.Should().Equal([101]);

        releaseOffset101.TrySetResult();
        await _StoredSignal(stored, 103).Task.Bounded();
        committedOffsets.Should().Equal([101, 103]);

        consumer.DidNotReceiveWithAnyArgs().Commit(default(ConsumeResult<string, byte[]>)!);
    }

    [Fact]
    public async Task should_commit_past_skipped_offsets_when_processing_concurrently()
    {
        // given — a tombstone sits between two records. It is never dispatched to a handler, so the
        // commit watermark has to account for it in the poll loop or the partition stalls on it.
        using var gate = new IdlePollGate();
        var consumer = _CreateConsumerYielding(
            gate,
            _CreateConsumeResult(100),
            _CreateTombstoneResult(101),
            _CreateConsumeResult(102)
        );
        var (_, stored, _) = _TrackStoredOffsets(consumer);
        await using var client = _CreateClient(concurrency: 2, consumer: consumer);
        client.OnMessageCallback = async (_, sender) => await client.CommitAsync(sender).ConfigureAwait(false);

        await using var scope = _StartListening(client, gate);

        // then — 103 is only reachable if the tombstone at 101 moved the watermark
        await _StoredSignal(stored, 103).Task.Bounded();
    }

    [Theory]
    [InlineData(false, 1, 101)]
    [InlineData(true, 1, 100)]
    [InlineData(false, 2, 101)]
    [InlineData(true, 2, 100)]
    public async Task should_commit_trailing_undispatched_offset_when_listening_async(
        bool isPartitionEof,
        int concurrency,
        long expectedOffset
    )
    {
        using var gate = new IdlePollGate();
        var consumeResult = isPartitionEof ? _CreateEndOfPartitionResult(100) : _CreateTombstoneResult(100);
        var consumer = _CreateConsumerYielding(gate, consumeResult);
        var (committedOffsets, _, firstStored) = _TrackStoredOffsets(consumer);

        await using var client = _CreateClient(concurrency: checked((byte)concurrency), consumer: consumer);
        client.PartitionsAssigned([consumeResult.TopicPartition]);
        var callbackCount = 0;
        client.OnMessageCallback = (_, _) =>
        {
            Interlocked.Increment(ref callbackCount);
            return Task.CompletedTask;
        };

        await using var scope = _StartListening(client, gate);

        await firstStored.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        committedOffsets.Should().Equal([expectedOffset]);
        Volatile.Read(ref callbackCount).Should().Be(0);
        consumer.DidNotReceiveWithAnyArgs().Commit(default(ConsumeResult<string, byte[]>)!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_ignore_tracked_delivery_from_before_reassignment_when_settling(bool commit)
    {
        using var gate = new IdlePollGate();
        var consumeResult = _CreateConsumeResult(42);
        var consumer = _CreateConsumerYielding(gate, consumeResult);
        await using var client = _CreateClient(concurrency: 2, consumer: consumer);
        client.PartitionsAssigned([consumeResult.TopicPartition]);

        var capturedSender = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (_, sender) =>
        {
            capturedSender.TrySetResult(sender!);
            return Task.CompletedTask;
        };

        await using var scope = _StartListening(client, gate);
        var sender = await capturedSender.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        // when
        client.PartitionsRevoked([consumeResult.TopicPartitionOffset]);
        client.PartitionsAssigned([consumeResult.TopicPartition]);
        if (commit)
        {
            await client.CommitAsync(sender, AbortToken);
            consumer.DidNotReceiveWithAnyArgs().StoreOffset(default(TopicPartitionOffset)!);
        }
        else
        {
            await client.RejectAsync(sender, AbortToken);
            consumer.DidNotReceiveWithAnyArgs().Seek(default!);
        }
    }

    // -------------------------------------------------------------------------
    // PauseAsync / ResumeAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task pause_async_is_idempotent_when_called_twice()
    {
        await using var client = _CreateClient();
        await client.PauseAsync(AbortToken);
        await client.PauseAsync(AbortToken);
    }

    [Fact]
    public async Task resume_async_is_noop_when_not_paused()
    {
        await using var client = _CreateClient();
        await client.ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task pause_async_then_resume_async_completes_full_cycle()
    {
        await using var client = _CreateClient();
        await client.PauseAsync(AbortToken);
        await client.ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task pause_async_is_noop_after_disposal()
    {
        var client = _CreateClient();
        await client.DisposeAsync();
        await client.PauseAsync(AbortToken);
    }

    [Fact]
    public async Task resume_async_is_noop_after_disposal()
    {
        var client = _CreateClient();
        await client.DisposeAsync();
        await client.ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task resume_async_is_idempotent_after_resume()
    {
        await using var client = _CreateClient();
        await client.PauseAsync(AbortToken);
        await client.ResumeAsync(AbortToken);
        await client.ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task should_keep_circuit_paused_so_retry_resumes_when_consumer_resume_throws()
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var assignment = new List<TopicPartition> { new("orders", new Partition(0)) };
        consumer.Assignment.Returns(assignment);
        var resumeCalls = 0;
        consumer
            .When(c => c.Resume(Arg.Any<IEnumerable<TopicPartition>>()))
            .Do(_ =>
            {
                if (Interlocked.Increment(ref resumeCalls) == 1)
                {
                    throw new KafkaException(new Error(ErrorCode.Local_State, "transient resume error"));
                }
            });

        await using var client = _CreateClient(consumer: consumer);
        client.Connect();
        await client.PauseAsync(AbortToken);

        await FluentActions
            .Awaiting(() => client.ResumeAsync(AbortToken).AsTask())
            .Should()
            .ThrowAsync<KafkaException>();

        await client.ResumeAsync(AbortToken);

        resumeCalls.Should().Be(2);
    }

    [Fact]
    public async Task should_keep_circuit_closed_so_retry_pauses_when_consumer_pause_throws()
    {
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var assignment = new List<TopicPartition> { new("orders", new Partition(0)) };
        consumer.Assignment.Returns(assignment);
        var pauseCalls = 0;
        consumer
            .When(c => c.Pause(Arg.Any<IEnumerable<TopicPartition>>()))
            .Do(_ =>
            {
                if (Interlocked.Increment(ref pauseCalls) == 1)
                {
                    throw new KafkaException(new Error(ErrorCode.Local_State, "transient pause error"));
                }
            });

        await using var client = _CreateClient(consumer: consumer);
        client.Connect();

        await FluentActions
            .Awaiting(() => client.PauseAsync(AbortToken).AsTask())
            .Should()
            .ThrowAsync<KafkaException>();

        await client.PauseAsync(AbortToken);

        pauseCalls.Should().Be(2);
    }

    [Fact]
    public async Task should_seek_without_commit_when_custom_headers_builder_throws()
    {
        var throwingOptions = Options.Create(
            new KafkaMessagingOptions
            {
                Servers = "localhost:9092",
                CustomHeadersBuilder = (_, _) => throw new InvalidOperationException("bad header builder"),
            }
        );

        using var gate = new IdlePollGate();
        var consumer = _CreateConsumerYielding(gate, _CreateConsumeResult(5, value: [1]));
        var seekCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.WhenForAnyArgs(c => c.Seek(default!)).Do(_ => seekCalled.TrySetResult());

        await using var client = _CreateClient(options: throwingOptions, consumer: consumer);
        client.OnMessageCallback = (_, _) => Task.CompletedTask;

        await using var scope = _StartListening(client, gate);
        await seekCalled.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        consumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 5));
        consumer.DidNotReceiveWithAnyArgs().StoreOffset(default(TopicPartitionOffset)!);
    }

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    public async Task should_seek_back_and_keep_listening_when_the_message_callback_throws(byte concurrency)
    {
        var record = _CreateConsumeResult(5);
        var log = new FakePartitionLog(record);
        var clock = new FakeTimeProvider();
        var services = new ServiceCollection()
            .AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, clock)
            .BuildServiceProvider();

        await using var client = _CreateClient(
            concurrency: concurrency,
            serviceProvider: services,
            consumer: log.Consumer
        );
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("callback failure");
            }

            secondAttempt.TrySetResult();
            return Task.CompletedTask;
        };
        var hold = log.NextPauseAsync(record.TopicPartition);

        await using var scope = _StartListening(client);
        await hold.Bounded();

        // The record's partition waits out the redelivery delay, which never exceeds 30 seconds.
        clock.Advance(TimeSpan.FromSeconds(31));
        await secondAttempt.Task.Bounded();

        // At concurrency 1 a redelivery that meets the failed handler's busy slot is sought back once more.
        log.Consumer.Received().Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 5));
        log.StoredOffsets.Should().BeEmpty();
        scope.Task.IsCompleted.Should().BeFalse("a callback failure must not end the listener");
    }

    [Fact]
    public async Task should_seek_back_and_keep_listening_when_a_callback_throws_while_its_partition_revoke_drains()
    {
        using var gate = new IdlePollGate();
        var consumeResult = _CreateConsumeResult(5);
        var consumer = _CreateConsumerYielding(gate, consumeResult);

        await using var client = _CreateClient(concurrency: 2, consumer: consumer);
        client.PartitionsAssigned([consumeResult.TopicPartition]);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (_, _) =>
        {
            callbackEntered.TrySetResult();
            await releaseCallback.Task.Bounded();
            throw new InvalidOperationException("callback failure");
        };
        var logs = new ConcurrentQueue<LogMessageEventArgs>();
        client.OnLogCallback = logs.Enqueue;

        await using var scope = _StartListening(client, gate, () => releaseCallback.TrySetResult());
        await callbackEntered.Task.Bounded();
        await gate.FirstIdlePoll.Bounded();

        // when: the revoke waits for the handler, which fails while the partition is still assigned
        var revokeTask = Task.Run(() => client.PartitionsRevoked([consumeResult.TopicPartitionOffset]), AbortToken);
        releaseCallback.SetResult();
        await revokeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: the failure releases the record to the next owner and is not latched as a listener failure
        consumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 5));
        consumer.DidNotReceiveWithAnyArgs().StoreOffset(default(TopicPartitionOffset)!);

        // Shutdown waits for every handler task to finish and logs one that faulted, so a callback failure latched as
        // a listener failure shows up here without waiting for the poll loop to notice it.
        await scope.CancelAsync();
        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);
        logs.Should()
            .NotContain(log => log.Reason!.Contains("draining in-flight Kafka handlers", StringComparison.Ordinal));
        var listened = async () => await scope.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await listened.Should().NotThrowAsync("a callback failure must not end the listener");
    }

    [Fact]
    public async Task should_skip_the_seek_and_keep_listening_when_a_callback_throws_after_its_partition_is_gone()
    {
        using var gate = new IdlePollGate();
        var consumeResult = _CreateConsumeResult(5);
        var consumer = _CreateConsumerYielding(gate, consumeResult);

        await using var client = _CreateClient(concurrency: 2, consumer: consumer);
        client.PartitionsAssigned([consumeResult.TopicPartition]);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (_, _) =>
        {
            callbackEntered.TrySetResult();
            await releaseCallback.Task.Bounded();
            callbackFinished.TrySetResult();
            throw new InvalidOperationException("callback failure");
        };
        var logs = new ConcurrentQueue<LogMessageEventArgs>();
        client.OnLogCallback = logs.Enqueue;

        await using var scope = _StartListening(client, gate, () => releaseCallback.TrySetResult());
        await callbackEntered.Task.Bounded();

        // when: the partition goes without a drain (lost, or a revoke whose drain timed out), then the handler fails
        client.PartitionsLost([consumeResult.TopicPartitionOffset]);
        releaseCallback.SetResult();
        await callbackFinished.Task.Bounded();

        // Shutdown waits for the handler task to finish, which is the only point after which a seek or a latched
        // failure for the lost partition can no longer appear; it also logs a handler that faulted.
        await scope.CancelAsync();
        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: the new owner reads the record from its committed offset, so this client neither seeks nor fails
        consumer.DidNotReceiveWithAnyArgs().Seek(default!);
        consumer.DidNotReceiveWithAnyArgs().StoreOffset(default(TopicPartitionOffset)!);
        logs.Should()
            .NotContain(log => log.Reason!.Contains("draining in-flight Kafka handlers", StringComparison.Ordinal));
        var listened = async () => await scope.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await listened.Should().NotThrowAsync("a callback failure on a partition this client lost is not fatal");
    }

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    public async Task should_fail_the_listener_when_seeking_back_after_a_callback_failure_throws(byte concurrency)
    {
        // Null gate lets the poll loop advance to observe a background handler's latched Seek failure.
        var consumer = _CreateConsumerYielding(gate: null, _CreateConsumeResult(5));
        consumer.WhenForAnyArgs(c => c.Seek(default!)).Do(_ => throw new KafkaException(ErrorCode.Local_Fatal));

        await using var client = _CreateClient(concurrency: concurrency, consumer: consumer);
        client.OnMessageCallback = (_, _) => throw new InvalidOperationException("callback failure");

        await using var scope = _StartListening(client, ignoreFaultOnDispose: true);
        var listening = () => scope.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        // then: the record stays unsettled, so only a rebuilt consumer can read it again from the last commit.
        await listening.Should().ThrowAsync<KafkaException>();
        consumer.DidNotReceiveWithAnyArgs().StoreOffset(default(TopicPartitionOffset)!);
    }

    [Fact]
    public async Task should_terminally_commit_when_required_header_is_missing()
    {
        var malformedOptions = Options.Create(
            new KafkaMessagingOptions
            {
                Servers = "localhost:9092",
                CustomHeadersBuilder = (_, _) =>
                    [new KeyValuePair<string, string>(Headless.Messaging.Headers.MessageId, string.Empty)],
            }
        );

        using var gate = new IdlePollGate();
        var consumer = _CreateConsumerYielding(gate, _CreateConsumeResult(5, value: [1]));
        var (_, _, commitCalled) = _TrackStoredOffsets(consumer);

        await using var client = _CreateClient(options: malformedOptions, consumer: consumer);
        var callbackInvoked = false;
        LogMessageEventArgs? loggedError = null;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };
        client.OnLogCallback = args =>
        {
            if (args.LogType == MqLogType.ConsumeError)
            {
                loggedError = args;
            }
        };

        await using var scope = _StartListening(client, gate);
        await commitCalled.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        // then — callback should not be invoked and the poison offset must not be sought for redelivery
        callbackInvoked.Should().BeFalse();
        consumer.Received(1).StoreOffset(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 6));
        consumer.DidNotReceiveWithAnyArgs().Seek(default!);
        loggedError.Should().NotBeNull();
        loggedError!.Reason.Should().Contain("terminally committed").And.NotContain("Messaging header");
    }

    [Fact]
    public async Task should_stamp_topic_as_transport_address_when_wire_header_spoofs_it()
    {
        using var gate = new IdlePollGate();
        var consumer = _CreateConsumerYielding(
            gate,
            _CreateConsumeResult(
                5,
                value: [1],
                extraHeaders: [(Headless.Messaging.Headers.TransportAddress, "spoofed.topic")]
            )
        );
        await using var client = _CreateClient(consumer: consumer);

        var delivered = new TaskCompletionSource<TransportMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (message, _) =>
        {
            delivered.TrySetResult(message);
            return Task.CompletedTask;
        };

        await using var scope = _StartListening(client, gate);
        var message = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        message
            .Headers.Should()
            .ContainKey(Headless.Messaging.Headers.TransportAddress)
            .WhoseValue.Should()
            .Be("orders.created");
    }

    [Fact]
    public async Task should_end_listening_when_a_topic_subscribed_by_name_is_deleted()
    {
        using var gate = new IdlePollGate();
        var consumer = _CreateConsumerYielding(gate);
        await using var client = _CreateClient(consumer: consumer);
        await client.SubscribeAsync(["orders.created"], AbortToken);

        await using var scope = _StartListening(client, gate, ignoreFaultOnDispose: true);

        // when: librdkafka reports the deleted topic through the error handler, not as a ConsumeException
        client.ConsumerError(
            new Error(ErrorCode.UnknownTopicOrPart, "orders.created [0]: topic does not exist (Broker: Unknown topic)")
        );
        gate.Grant();

        var act = () => scope.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        (await act.Should().ThrowAsync<ResourceProvisioningException>())
            .Which.Message.Should()
            .Contain("'orders.created'")
            .And.Contain("resources provision");
    }

    [Fact]
    public async Task should_keep_listening_when_a_topic_matched_only_by_pattern_is_deleted()
    {
        using var gate = new IdlePollGate();
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var polls = 0;
        var thirdPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer
            .Consume(default(TimeSpan))
            .ReturnsForAnyArgs(_ =>
            {
                if (Interlocked.Increment(ref polls) == 3)
                {
                    thirdPoll.TrySetResult();
                }

                return gate.Idle();
            });

        await using var client = _CreateClient(consumer: consumer);
        await client.SubscribeAsync(["orders.created", "^payments\\..*"], AbortToken);

        await using var scope = _StartListening(client, gate);

        // when: a topic the pattern matched goes away, which a pattern subscription expects
        client.ConsumerError(
            new Error(ErrorCode.UnknownTopicOrPart, "payments.old [0]: topic does not exist (Broker: Unknown topic)")
        );
        gate.Grant(2);
        await thirdPoll.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        // then: the loop passed its fault check twice after the error and kept polling
        scope.Task.IsCompleted.Should().BeFalse();
    }

    [Fact]
    public async Task should_report_main_config_bootstrap_servers_in_broker_address()
    {
        var options = Options.Create(
            new KafkaMessagingOptions
            {
                Servers = "default-broker:9092",
                MainConfig = { ["bootstrap.servers"] = "override-broker:9092" },
            }
        );

        await using var client = _CreateClient(options: options);

        client.BrokerAddress.Endpoint.Should().Be("override-broker:9092");
    }

    [Theory]
    [InlineData(ErrorCode.Local_Transport, MqLogType.ServerConnError)]
    [InlineData(ErrorCode.Local_AllBrokersDown, MqLogType.ServerConnError)]
    [InlineData(ErrorCode.Local_Resolve, MqLogType.ServerConnError)]
    [InlineData(ErrorCode.NetworkException, MqLogType.ServerConnError)]
    [InlineData(ErrorCode.RequestTimedOut, MqLogType.ServerConnError)]
    [InlineData(ErrorCode.BrokerNotAvailable, MqLogType.ServerConnError)]
    [InlineData(ErrorCode.UnknownTopicOrPart, MqLogType.ConsumeError)]
    [InlineData(ErrorCode.TopicAuthorizationFailed, MqLogType.ConsumeError)]
    [InlineData(ErrorCode.GroupAuthorizationFailed, MqLogType.ConsumeError)]
    [InlineData(ErrorCode.ClusterAuthorizationFailed, MqLogType.ConsumeError)]
    [InlineData(ErrorCode.SaslAuthenticationFailed, MqLogType.ConsumeError)]
    public async Task should_report_server_conn_error_only_for_connectivity_broker_errors(
        ErrorCode errorCode,
        MqLogType expectedLogType
    )
    {
        await using var client = _CreateClient();
        var reports = new List<MqLogType>();
        client.AttachCallbacks((_, _) => Task.CompletedTask, log => reports.Add(log.LogType));

        client.ConsumerError(new Error(errorCode, $"Simulated error {errorCode}"));

        reports.Should().Equal(expectedLogType);
    }

    private static ConsumeResult<string, byte[]> _CreateConsumeResult(
        long offset,
        int partition = 0,
        byte[]? value = null,
        params (string Key, string Value)[] extraHeaders
    )
    {
        var headers = _CreateHeaders();
        foreach (var (key, headerValue) in extraHeaders)
        {
            headers.Add(key, Encoding.UTF8.GetBytes(headerValue));
        }

        return new ConsumeResult<string, byte[]>
        {
            TopicPartitionOffset = new TopicPartitionOffset(
                "orders.created",
                new Partition(partition),
                new Offset(offset)
            ),
            Message = new Message<string, byte[]> { Value = value ?? BitConverter.GetBytes(offset), Headers = headers },
        };
    }

    private static Confluent.Kafka.Headers _CreateHeaders()
    {
        return
        [
            new Header(Headless.Messaging.Headers.MessageId, "msg-1"u8.ToArray()),
            new Header(Headless.Messaging.Headers.MessageName, "TestEvent"u8.ToArray()),
        ];
    }

    private static ConsumeResult<string, byte[]> _CreateTombstoneResult(long offset)
    {
        return new ConsumeResult<string, byte[]>
        {
            TopicPartitionOffset = new TopicPartitionOffset("orders.created", new Partition(0), new Offset(offset)),
            Message = new Message<string, byte[]> { Value = null!, Headers = [] },
        };
    }

    private static ConsumeResult<string, byte[]> _CreateEndOfPartitionResult(long logEndOffset)
    {
        return new ConsumeResult<string, byte[]>
        {
            TopicPartitionOffset = new TopicPartitionOffset(
                "orders.created",
                new Partition(0),
                new Offset(logEndOffset)
            ),
            IsPartitionEOF = true,
        };
    }

    private static TaskCompletionSource _StoredSignal(
        ConcurrentDictionary<long, TaskCompletionSource> stored,
        long offset
    )
    {
        return stored.GetOrAdd(offset, static _ => new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        ));
    }

    private sealed class ListeningScope : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(5));
        private readonly CancellationTokenRegistration _gateRegistration;
        private readonly Action? _onDispose;
        private readonly bool _ignoreFaultOnDispose;
        private readonly CancellationToken _abortToken;
        private bool _disposed;

        public ListeningScope(
            KafkaConsumerClient client,
            IdlePollGate? gate,
            Action? onDispose,
            bool ignoreFaultOnDispose,
            CancellationToken abortToken
        )
        {
            _onDispose = onDispose;
            _ignoreFaultOnDispose = ignoreFaultOnDispose;
            _abortToken = abortToken;
            _gateRegistration = gate?.OpenWhenCancelled(_cts.Token) ?? default;
            // Consume blocks, so run the loop off the test thread the way the consumer register does.
            Task = Task.Run(
                () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), _cts.Token).AsTask(),
                abortToken
            );
        }

        public Task Task { get; }

        public Task CancelAsync() => _cts.CancelAsync();

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _onDispose?.Invoke();
            await _cts.CancelAsync();

            try
            {
                if (!_ignoreFaultOnDispose)
                {
                    await Task.WaitAsync(TimeSpan.FromSeconds(2), _abortToken);
                }
            }
            finally
            {
                await _gateRegistration.DisposeAsync();
                _cts.Dispose();
            }
        }
    }
}
