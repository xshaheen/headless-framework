// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class KafkaConsumerClientTests : TestBase
{
    private readonly IOptions<KafkaMessagingOptions> _options = Options.Create(
        new KafkaMessagingOptions { Servers = "localhost:9092" }
    );

    private readonly IServiceProvider _serviceProvider = new ServiceCollection().BuildServiceProvider();

    [Fact]
    public async Task should_have_correct_broker_address()
    {
        // given, when
        await using var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);

        // then
        client.BrokerAddress.Name.Should().Be("kafka");
        client.BrokerAddress.Endpoint.Should().Be("localhost:9092");
    }

    [Fact]
    public async Task should_sanitize_broker_address_when_credentials_are_present()
    {
        // given
        var credentialedOptions = Options.Create(new KafkaMessagingOptions { Servers = "user:secret@broker:9092" });

        // when
        await using var client = new KafkaConsumerClient("test-group", 1, credentialedOptions, _serviceProvider);

        // then
        client.BrokerAddress.Name.Should().Be("kafka");
        client.BrokerAddress.Endpoint.Should().Be("broker:9092");
    }

    [Fact]
    public async Task should_throw_when_subscribing_with_null_topics()
    {
        // given
        await using var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);

        // when
        var act = async () => await client.SubscribeAsync(null!);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_throw_when_fetching_null_topics()
    {
        // given
        await using var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);

        // when
        var act = async () => await client.FetchMessageNamesAsync(null!);

        // then
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_return_topics_when_fetch_message_names_async()
    {
        // given
        var options = Options.Create(
            new KafkaMessagingOptions
            {
                Servers = "localhost:9092",
                MainConfig = { ["allow.auto.create.topics"] = "false" },
            }
        );
        await using var client = new KafkaConsumerClient("test-group", 1, options, _serviceProvider);
        client.OnLogCallback = _ => { }; // Set callback to avoid null ref

        // when
        var result = await client.FetchMessageNamesAsync(["topic1", "topic2"], AbortToken);

        // then
        result.Should().HaveCount(2);
        result.Should().Contain("topic1");
        result.Should().Contain("topic2");
    }

    [Fact]
    public async Task should_log_topic_creation_failure_when_no_log_callback_is_attached()
    {
        // given
        var adminClient = Substitute.For<IAdminClient>();
        adminClient
            .CreateTopicsAsync(Arg.Any<IEnumerable<TopicSpecification>>(), Arg.Any<CreateTopicsOptions>())
            .Returns(Task.FromException(new KafkaException(ErrorCode.BrokerNotAvailable)));
        var logger = new CapturingLogger<KafkaConsumerClient>();
        var serviceProvider = new ServiceCollection()
            .AddSingleton<ILogger<KafkaConsumerClient>>(logger)
            .BuildServiceProvider();

        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            serviceProvider,
            adminClientFactory: _ => adminClient,
            provisionsTopology: true
        );

        // when
        var result = await client.FetchMessageNamesAsync(["orders.created"], AbortToken);

        // then
        result.Should().ContainSingle().Which.Should().Be("orders.created");
        logger
            .Entries.Should()
            .ContainSingle()
            .Which.Should()
            .Match<(LogLevel Level, string Message)>(e =>
                e.Level == LogLevel.Warning && e.Message.Contains(nameof(KafkaException), StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_create_only_the_concrete_topics_of_a_runtime_subscription()
    {
        // given
        var adminClient = Substitute.For<IAdminClient>();
        adminClient
            .CreateTopicsAsync(Arg.Any<IEnumerable<TopicSpecification>>(), Arg.Any<CreateTopicsOptions>())
            .Returns(Task.CompletedTask);

        await using IConsumerClient client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            adminClientFactory: _ => adminClient,
            provisionsTopology: true
        );

        // when
        var result = await client.FetchMessageNamesAsync(["orders.created", "orders.*"], AbortToken);

        // then
        result.Should().Contain("orders.created");
        result.Should().Contain(x => x.StartsWith("^orders\\.", StringComparison.Ordinal));
        await adminClient
            .Received(1)
            .CreateTopicsAsync(
                Arg.Is<IEnumerable<TopicSpecification>>(specs =>
                    specs.Select(x => x.Name).SequenceEqual(new[] { "orders.created" })
                ),
                Arg.Any<CreateTopicsOptions>()
            );
    }

    [Fact]
    public async Task should_create_no_topic_when_the_deployment_provisions_the_subscription()
    {
        // given
        var adminClient = Substitute.For<IAdminClient>();
        var adminClients = 0;
        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            adminClientFactory: _ =>
            {
                adminClients++;
                return adminClient;
            }
        );

        // when
        var result = await client.FetchMessageNamesAsync(["orders.created"], AbortToken);

        // then
        result.Should().Equal("orders.created");
        adminClients
            .Should()
            .Be(0, "resources provision creates the topic, so starting the consumer opens no admin client");
    }

    [Fact]
    public void should_leave_broker_topic_auto_creation_off_unless_main_config_sets_it()
    {
        // given
        var defaults = new KafkaMessagingOptions { Servers = "localhost:9092" };
        var explicitOn = new KafkaMessagingOptions
        {
            Servers = "localhost:9092",
            MainConfig = { ["allow.auto.create.topics"] = "true" },
        };

        // when
        var defaultConfig = KafkaConsumerClient.BuildConfig(defaults, "orders", consumerConfig: null);
        var explicitConfig = KafkaConsumerClient.BuildConfig(explicitOn, "orders", consumerConfig: null);

        // then
        defaultConfig.AllowAutoCreateTopics.Should().BeFalse();
        explicitConfig.AllowAutoCreateTopics.Should().BeTrue();
    }

    [Fact]
    public async Task should_seek_failed_offset_when_reject_async()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.Connect();
        var consumeResult = new ConsumeResult<string, byte[]>
        {
            TopicPartitionOffset = new TopicPartitionOffset("orders.created", new Partition(2), new Offset(17)),
            Message = new Message<string, byte[]> { Value = [1], Headers = _CreateHeaders() },
        };

        // when
        await client.RejectAsync(consumeResult, AbortToken);

        // then
        consumer.Received(1).Seek(consumeResult.TopicPartitionOffset);
    }

    [Fact]
    public async Task should_ignore_offset_after_partition_is_revoked_when_commit_async()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.Connect();
        var consumeResult = _CreateConsumeResult(17);
        client.PartitionsAssigned([consumeResult.TopicPartition]);

        // when
        client.PartitionsRevoked([consumeResult.TopicPartitionOffset]);
        await client.CommitAsync(consumeResult, AbortToken);

        // then
        consumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
    }

    [Fact]
    public async Task should_ignore_offset_after_partition_is_lost_when_reject_async()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.Connect();
        var consumeResult = _CreateConsumeResult(17);
        client.PartitionsAssigned([consumeResult.TopicPartition]);

        // when
        client.PartitionsLost([consumeResult.TopicPartitionOffset]);
        await client.RejectAsync(consumeResult, AbortToken);

        // then
        consumer.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
    }

    [Fact]
    public async Task should_apply_consumer_isolation_level_config_when_connect()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        ConsumerConfig? capturedConfig = null;

        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            new KafkaConsumerConfig(IsolationLevel.ReadCommitted),
            consumerFactory: config =>
            {
                capturedConfig = config;
                return consumer;
            }
        );

        // when
        client.Connect();

        // then
        capturedConfig!.IsolationLevel.Should().Be(IsolationLevel.ReadCommitted);
    }

    [Fact]
    public async Task should_use_queue_message_name_as_the_same_consumer_group_on_every_host()
    {
        // given - two hosts consuming one Queue message
        var groupIds = new List<string?>();

        await using var first = new KafkaConsumerClient(
            "orders.created",
            1,
            _options,
            _serviceProvider,
            consumerFactory: config =>
            {
                groupIds.Add(config.GroupId);
                return Substitute.For<IConsumer<string, byte[]>>();
            }
        );
        await using var second = new KafkaConsumerClient(
            "orders.created",
            1,
            _options,
            _serviceProvider,
            consumerFactory: config =>
            {
                groupIds.Add(config.GroupId);
                return Substitute.For<IConsumer<string, byte[]>>();
            }
        );

        // when
        first.Connect();
        second.Connect();

        // then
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
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        using var gate = new IdlePollGate();
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                var callIndex = Interlocked.Increment(ref consumeCallCount);
                return callIndex switch
                {
                    1 => new ConsumeResult<string, byte[]>
                    {
                        TopicPartitionOffset = new TopicPartitionOffset(
                            "orders.created",
                            new Partition(0),
                            new Offset(0)
                        ),
                        Message = new Message<string, byte[]> { Value = [1], Headers = _CreateHeaders() },
                    },
                    2 => new ConsumeResult<string, byte[]>
                    {
                        TopicPartitionOffset = new TopicPartitionOffset(
                            "orders.created",
                            new Partition(0),
                            new Offset(1)
                        ),
                        Message = new Message<string, byte[]> { Value = [2], Headers = _CreateHeaders() },
                    },
                    _ => gate.Idle(),
                };
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            2,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );

        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;

        client.OnMessageCallback = async (_, _) =>
        {
            var current = Interlocked.Increment(ref callbackCount);
            if (current == 1)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
                return;
            }

            secondStarted.TrySetResult();
        };
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var gateRegistration = gate.OpenWhenCancelled(cts.Token);

        // when
        // Consume blocks, so run the loop off the test thread the way the consumer register does.
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);

            // then
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        }
        finally
        {
            releaseFirst.TrySetResult();
            await cts.CancelAsync();
            await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        }
    }

    [Fact]
    public async Task should_block_in_consume_on_a_dedicated_thread_instead_of_a_thread_pool_thread()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        using var gate = new IdlePollGate();
        var consumeOnPoolThread = new ConcurrentQueue<bool>();
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                consumeOnPoolThread.Enqueue(Thread.CurrentThread.IsThreadPoolThread);
                polled.TrySetResult();
                return gate.Idle();
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var gateRegistration = gate.OpenWhenCancelled(cts.Token);

        // when
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        try
        {
            await polled.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        }

        // then
        consumeOnPoolThread.Should().NotBeEmpty().And.OnlyContain(onPool => !onPool);
    }

    [Fact]
    public async Task should_not_commit_past_inflight_lower_offsets_when_commit_async_processing_concurrently()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        using var gate = new IdlePollGate();
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                var callIndex = Interlocked.Increment(ref consumeCallCount);

                return callIndex switch
                {
                    1 => _CreateConsumeResult(100),
                    2 => _CreateConsumeResult(101),
                    3 => _CreateConsumeResult(102),
                    _ => gate.Idle(),
                };
            });

        var committedOffsets = new ConcurrentQueue<long>();
        var stored = new ConcurrentDictionary<long, TaskCompletionSource>();
        consumer
            .When(c => c.StoreOffset(Arg.Any<TopicPartitionOffset>()))
            .Do(call =>
            {
                var offset = call.Arg<TopicPartitionOffset>().Offset.Value;
                committedOffsets.Enqueue(offset);
                _StoredSignal(stored, offset).TrySetResult();
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            3,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );

        var releaseOffset100 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOffset101 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var highOffsetCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        client.OnMessageCallback = async (message, sender) =>
        {
            var offset = BitConverter.ToInt64(message.Body.Span);

            switch (offset)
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
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var gateRegistration = gate.OpenWhenCancelled(cts.Token);
        // Consume blocks, so run the loop off the test thread the way the consumer register does.
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        try
        {
            await highOffsetCommitted.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            committedOffsets.Should().BeEmpty("offset 102 cannot commit while 100 and 101 are still in flight");

            releaseOffset100.TrySetResult();
            await _StoredSignal(stored, 101).Task.Bounded();
            committedOffsets.Should().Equal([101]);

            releaseOffset101.TrySetResult();
            await _StoredSignal(stored, 103).Task.Bounded();
            committedOffsets.Should().Equal([101, 103]);

            consumer.DidNotReceive().Commit(Arg.Any<ConsumeResult<string, byte[]>>());
        }
        finally
        {
            releaseOffset100.TrySetResult();
            releaseOffset101.TrySetResult();
            await cts.CancelAsync();
            await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        }
    }

    [Fact]
    public async Task should_commit_past_skipped_offsets_when_processing_concurrently()
    {
        // given — a tombstone sits between two records. It is never dispatched to a handler, so the
        // commit watermark has to account for it in the poll loop or the partition stalls on it.
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        using var gate = new IdlePollGate();
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                var callIndex = Interlocked.Increment(ref consumeCallCount);

                return callIndex switch
                {
                    1 => _CreateConsumeResult(100),
                    2 => _CreateTombstoneResult(101),
                    3 => _CreateConsumeResult(102),
                    _ => gate.Idle(),
                };
            });

        var committedOffsets = new ConcurrentQueue<long>();
        var stored = new ConcurrentDictionary<long, TaskCompletionSource>();
        consumer
            .When(c => c.StoreOffset(Arg.Any<TopicPartitionOffset>()))
            .Do(call =>
            {
                var offset = call.Arg<TopicPartitionOffset>().Offset.Value;
                committedOffsets.Enqueue(offset);
                _StoredSignal(stored, offset).TrySetResult();
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            2,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );

        client.OnMessageCallback = async (_, sender) => await client.CommitAsync(sender).ConfigureAwait(false);
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var gateRegistration = gate.OpenWhenCancelled(cts.Token);

        // when
        // Consume blocks, so run the loop off the test thread the way the consumer register does.
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        try
        {
            // then — 103 is only reachable if the tombstone at 101 moved the watermark
            await _StoredSignal(stored, 103).Task.Bounded();
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        }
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
        // given
        using var cts = new CancellationTokenSource();
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeResult = isPartitionEof ? _CreateEndOfPartitionResult(100) : _CreateTombstoneResult(100);
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref consumeCallCount) == 1)
                {
                    return consumeResult;
                }

                cts.Token.WaitHandle.WaitOne();

                return null!;
            });

        var committedOffsets = new ConcurrentQueue<long>();
        var commitObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer
            .When(c => c.StoreOffset(Arg.Any<TopicPartitionOffset>()))
            .Do(call =>
            {
                committedOffsets.Enqueue(call.Arg<TopicPartitionOffset>().Offset.Value);

                commitObserved.TrySetResult();
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            checked((byte)concurrency),
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.PartitionsAssigned([consumeResult.TopicPartition]);
        var callbackCount = 0;
        client.OnMessageCallback = (_, _) =>
        {
            Interlocked.Increment(ref callbackCount);

            return Task.CompletedTask;
        };
        client.OnLogCallback = _ => { };

        // when — Consume is a synchronous Kafka API. Run the poll loop on a worker so the trailing-only
        // fake can block after its marker without preventing this test from observing the commit.
        var listeningTask = Task.Run(
            async () => await client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token),
            CancellationToken.None
        );

        try
        {
            await commitObserved.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            // then
            committedOffsets.Should().Equal([expectedOffset]);
            Volatile.Read(ref callbackCount).Should().Be(0);
            consumer.DidNotReceive().Commit(Arg.Any<ConsumeResult<string, byte[]>>());
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        }
    }

    [Fact]
    public async Task should_ignore_tracked_delivery_from_before_reassignment_when_commit_async()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        using var gate = new IdlePollGate();
        var consumeResult = _CreateConsumeResult(42);
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref consumeCallCount) == 1)
                {
                    return consumeResult;
                }

                return gate.Idle();
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            2,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.PartitionsAssigned([consumeResult.TopicPartition]);
        var capturedSender = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (_, sender) =>
        {
            capturedSender.TrySetResult(sender!);
            return Task.CompletedTask;
        };
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var gateRegistration = gate.OpenWhenCancelled(cts.Token);
        // Consume blocks, so run the loop off the test thread the way the consumer register does.
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        try
        {
            var sender = await capturedSender.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            // when
            client.PartitionsRevoked([consumeResult.TopicPartitionOffset]);
            client.PartitionsAssigned([consumeResult.TopicPartition]);
            await client.CommitAsync(sender, AbortToken);

            // then
            consumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        }
    }

    [Fact]
    public async Task should_ignore_tracked_delivery_from_before_reassignment_when_reject_async()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        using var gate = new IdlePollGate();
        var consumeResult = _CreateConsumeResult(42);
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref consumeCallCount) == 1)
                {
                    return consumeResult;
                }

                return gate.Idle();
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            2,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.PartitionsAssigned([consumeResult.TopicPartition]);
        var capturedSender = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (_, sender) =>
        {
            capturedSender.TrySetResult(sender!);
            return Task.CompletedTask;
        };
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var gateRegistration = gate.OpenWhenCancelled(cts.Token);
        // Consume blocks, so run the loop off the test thread the way the consumer register does.
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        try
        {
            var sender = await capturedSender.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            // when
            client.PartitionsRevoked([consumeResult.TopicPartitionOffset]);
            client.PartitionsAssigned([consumeResult.TopicPartition]);
            await client.RejectAsync(sender, AbortToken);

            // then
            consumer.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
        }
    }

    // -------------------------------------------------------------------------
    // PauseAsync / ResumeAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task pause_async_is_idempotent_when_called_twice()
    {
        // given
        await using var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);

        // when — no consumer built yet, but should not throw
        await client.PauseAsync(AbortToken);
        await client.PauseAsync(AbortToken);

        // then — no exception
    }

    [Fact]
    public async Task resume_async_is_noop_when_not_paused()
    {
        // given
        await using var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);

        // when — never paused, resume should be a no-op
        await client.ResumeAsync(AbortToken);

        // then — no exception
    }

    [Fact]
    public async Task pause_async_then_resume_async_completes_full_cycle()
    {
        // given
        await using var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);

        // when
        await client.PauseAsync(AbortToken);
        await client.ResumeAsync(AbortToken);

        // then — no exception, state restored
    }

    [Fact]
    public async Task pause_async_is_noop_after_disposal()
    {
        // given
        var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);
        await client.DisposeAsync();

        // when — should not throw
        await client.PauseAsync(AbortToken);
    }

    [Fact]
    public async Task resume_async_is_noop_after_disposal()
    {
        // given
        var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);
        await client.DisposeAsync();

        // when — should not throw
        await client.ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task resume_async_is_idempotent_after_resume()
    {
        // given
        await using var client = new KafkaConsumerClient("test-group", 1, _options, _serviceProvider);

        // when
        await client.PauseAsync(AbortToken);
        await client.ResumeAsync(AbortToken);
        await client.ResumeAsync(AbortToken); // second resume is no-op

        // then — no exception
    }

    [Fact]
    public async Task should_seek_without_commit_when_custom_headers_builder_throws()
    {
        // given
        var throwingOptions = Options.Create(
            new KafkaMessagingOptions
            {
                Servers = "localhost:9092",
                CustomHeadersBuilder = (_, _) => throw new InvalidOperationException("bad header builder"),
            }
        );

        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeCallCount = 0;
        var seekCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref consumeCallCount) == 1)
                {
                    return new ConsumeResult<string, byte[]>
                    {
                        TopicPartitionOffset = new TopicPartitionOffset(
                            "orders.created",
                            new Partition(0),
                            new Offset(5)
                        ),
                        Message = new Message<string, byte[]> { Value = [1], Headers = _CreateHeaders() },
                    };
                }

                throw new OperationCanceledException();
            });

        consumer.When(instance => instance.Seek(Arg.Any<TopicPartitionOffset>())).Do(_ => seekCalled.TrySetResult());

        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            throwingOptions,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.OnMessageCallback = (_, _) => Task.CompletedTask;
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // Consume blocks, so run the loop off the test thread the way the consumer register does.
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );
        try
        {
            // when
            await seekCalled.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            // then
            consumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 5));
            consumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
            }
#pragma warning disable ERP022 // Best-effort cleanup observes the expected mocked cancellation.
            catch
            {
                // Best-effort cleanup only.
            }
#pragma warning restore ERP022
        }
    }

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    public async Task should_seek_back_and_keep_listening_when_the_message_callback_throws(byte concurrency)
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var handedOut = 0;
        var seeks = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                // A broker hands the record out once, and again only after the seek back: never two copies at once.
                var allowed = Volatile.Read(ref seeks) == 0 ? 1 : 2;
                var current = Volatile.Read(ref handedOut);

                return current < allowed && Interlocked.CompareExchange(ref handedOut, current + 1, current) == current
                    ? _CreateConsumeResult(5)
                    : null;
            });
        consumer
            .When(instance => instance.Seek(Arg.Any<TopicPartitionOffset>()))
            .Do(_ => Interlocked.Increment(ref seeks));

        await using var client = new KafkaConsumerClient(
            "test-group",
            concurrency,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        var attempts = 0;
        var secondAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (_, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("callback failure");
            }

            // The record is handed out again only after the seek back, so a second attempt proves the seek ran.
            secondAttempt.TrySetResult();

            return Task.CompletedTask;
        };
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        // when
        await secondAttempt.Task.Bounded();

        // then
        consumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 5));
        consumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
        listeningTask.IsCompleted.Should().BeFalse("a callback failure must not end the listener");

        await cts.CancelAsync();
        await listeningTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
    }

    [Fact]
    public async Task should_seek_back_and_keep_listening_when_a_callback_throws_while_its_partition_revoke_drains()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeResult = _CreateConsumeResult(5);
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ => Interlocked.Increment(ref consumeCallCount) == 1 ? consumeResult : null);

        await using var client = new KafkaConsumerClient(
            "test-group",
            2,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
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

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );
        await callbackEntered.Task.Bounded();

        // when: the revoke waits for the handler, which fails while the partition is still assigned
        var revokeTask = Task.Run(() => client.PartitionsRevoked([consumeResult.TopicPartitionOffset]), AbortToken);
        releaseCallback.SetResult();
        await revokeTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: the failure releases the record to the next owner and is not latched as a listener failure
        consumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 5));
        consumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());

        // Shutdown waits for every handler task to finish and logs one that faulted, so a callback failure latched as
        // a listener failure shows up here without waiting for the poll loop to notice it.
        await cts.CancelAsync();
        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);
        logs.Should()
            .NotContain(log => log.Reason!.Contains("draining in-flight Kafka handlers", StringComparison.Ordinal));
        var listened = async () => await listeningTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await listened.Should().NotThrowAsync("a callback failure must not end the listener");
    }

    [Fact]
    public async Task should_skip_the_seek_and_keep_listening_when_a_callback_throws_after_its_partition_is_gone()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeResult = _CreateConsumeResult(5);
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ => Interlocked.Increment(ref consumeCallCount) == 1 ? consumeResult : null);

        await using var client = new KafkaConsumerClient(
            "test-group",
            2,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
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

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );
        await callbackEntered.Task.Bounded();

        // when: the partition goes without a drain (lost, or a revoke whose drain timed out), then the handler fails
        client.PartitionsLost([consumeResult.TopicPartitionOffset]);
        releaseCallback.SetResult();
        await callbackFinished.Task.Bounded();

        // Shutdown waits for the handler task to finish, which is the only point after which a seek or a latched
        // failure for the lost partition can no longer appear; it also logs a handler that faulted.
        await cts.CancelAsync();
        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then: the new owner reads the record from its committed offset, so this client neither seeks nor fails
        consumer.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
        consumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
        logs.Should()
            .NotContain(log => log.Reason!.Contains("draining in-flight Kafka handlers", StringComparison.Ordinal));
        var listened = async () => await listeningTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        await listened.Should().NotThrowAsync("a callback failure on a partition this client lost is not fatal");
    }

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    public async Task should_fail_the_listener_when_seeking_back_after_a_callback_failure_throws(byte concurrency)
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ => Interlocked.Increment(ref consumeCallCount) == 1 ? _CreateConsumeResult(5) : null);
        consumer
            .When(instance => instance.Seek(Arg.Any<TopicPartitionOffset>()))
            .Do(_ => throw new KafkaException(ErrorCode.Local_Fatal));

        await using var client = new KafkaConsumerClient(
            "test-group",
            concurrency,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.OnMessageCallback = (_, _) => throw new InvalidOperationException("callback failure");
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // when
        var listening = () =>
            Task.Run(() => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(), AbortToken)
                .WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

        // then: the record stays unsettled, so only a rebuilt consumer can read it again from the last commit.
        await listening.Should().ThrowAsync<KafkaException>();
        consumer.DidNotReceive().StoreOffset(Arg.Any<TopicPartitionOffset>());
    }

    [Fact]
    public async Task should_terminally_commit_when_required_header_is_missing()
    {
        // given
        var malformedOptions = Options.Create(
            new KafkaMessagingOptions
            {
                Servers = "localhost:9092",
                CustomHeadersBuilder = (_, _) =>
                    [new KeyValuePair<string, string>(Headless.Messaging.Headers.MessageId, string.Empty)],
            }
        );

        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeCallCount = 0;
        var commitCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref consumeCallCount) == 1)
                {
                    return new ConsumeResult<string, byte[]>
                    {
                        TopicPartitionOffset = new TopicPartitionOffset(
                            "orders.created",
                            new Partition(0),
                            new Offset(5)
                        ),
                        Message = new Message<string, byte[]> { Value = [1], Headers = _CreateHeaders() },
                    };
                }

                // Block to avoid tight spin — throw OCE when cancellation fires
                throw new OperationCanceledException();
            });

        consumer.When(c => c.StoreOffset(Arg.Any<TopicPartitionOffset>())).Do(_ => commitCalled.TrySetResult());

        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            malformedOptions,
            _serviceProvider,
            consumerFactory: _ => consumer
        );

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

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // when — ListeningAsync will fault after the terminal commit; we only need to observe the commit signal
        // Consume blocks, so run the loop off the test thread the way the consumer register does.
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );
        try
        {
            await commitCalled.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            // Observe the faulted task to prevent unobserved exception
            try
            {
                await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
            }
#pragma warning disable ERP022 // Unobserved exception in generic exception handler
            catch
            {
                // Expected — mock throws OCE on second Consume call.
            }
#pragma warning restore ERP022

            // then — callback should not be invoked and the poison offset must not be sought for redelivery
            callbackInvoked.Should().BeFalse();
            consumer.Received(1).StoreOffset(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 6));
            consumer.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
            loggedError.Should().NotBeNull();
            loggedError!.Reason.Should().Contain("terminally committed").And.NotContain("Messaging header");
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
            }
#pragma warning disable ERP022 // Unobserved exception in generic exception handler
            catch
            {
                // Best-effort cleanup only.
            }
#pragma warning restore ERP022 // Unobserved exception in generic exception handler
        }
    }

    [Fact]
    public async Task should_stamp_topic_as_transport_address_when_wire_header_spoofs_it()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        var consumeCallCount = 0;
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref consumeCallCount) == 1)
                {
                    var headers = _CreateHeaders();
                    headers.Add(Headless.Messaging.Headers.TransportAddress, "spoofed.topic"u8.ToArray());

                    return new ConsumeResult<string, byte[]>
                    {
                        TopicPartitionOffset = new TopicPartitionOffset(
                            "orders.created",
                            new Partition(0),
                            new Offset(5)
                        ),
                        Message = new Message<string, byte[]> { Value = [1], Headers = headers },
                    };
                }

                throw new OperationCanceledException();
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );

        var delivered = new TaskCompletionSource<TransportMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (message, _) =>
        {
            delivered.TrySetResult(message);
            return Task.CompletedTask;
        };
        client.OnLogCallback = _ => { };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var listeningTask = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        try
        {
            // when
            var message = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            // then
            message
                .Headers.Should()
                .ContainKey(Headless.Messaging.Headers.TransportAddress)
                .WhoseValue.Should()
                .Be("orders.created");
        }
        finally
        {
            await cts.CancelAsync();
            try
            {
                await listeningTask.WaitAsync(TimeSpan.FromSeconds(1), AbortToken);
            }
#pragma warning disable ERP022 // Best-effort cleanup observes the expected mocked cancellation.
            catch
            {
                // Best-effort cleanup only.
            }
#pragma warning restore ERP022
        }
    }

    [Fact]
    public async Task should_end_listening_when_a_topic_subscribed_by_name_is_deleted()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        using var gate = new IdlePollGate();
        consumer.Consume(Arg.Any<TimeSpan>()).Returns(_ => gate.Idle());

        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.OnLogCallback = _ => { };
        await client.SubscribeAsync(["orders.created"], AbortToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var gateRegistration = gate.OpenWhenCancelled(cts.Token);
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        // when: librdkafka reports the deleted topic through the error handler, not as a ConsumeException
        client.ConsumerError(
            new Error(ErrorCode.UnknownTopicOrPart, "orders.created [0]: topic does not exist (Broker: Unknown topic)")
        );
        gate.Grant();

        // then
        var act = () => listeningTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        (await act.Should().ThrowAsync<ResourceProvisioningException>())
            .Which.Message.Should()
            .Contain("'orders.created'")
            .And.Contain("resources provision");
    }

    [Fact]
    public async Task should_keep_listening_when_a_topic_matched_only_by_pattern_is_deleted()
    {
        // given
        var consumer = Substitute.For<IConsumer<string, byte[]>>();
        using var gate = new IdlePollGate();
        var polls = 0;
        var thirdPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer
            .Consume(Arg.Any<TimeSpan>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref polls) == 3)
                {
                    thirdPoll.TrySetResult();
                }

                return gate.Idle();
            });

        await using var client = new KafkaConsumerClient(
            "test-group",
            1,
            _options,
            _serviceProvider,
            consumerFactory: _ => consumer
        );
        client.OnLogCallback = _ => { };
        await client.SubscribeAsync(["orders.created", "^payments\\..*"], AbortToken);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var gateRegistration = gate.OpenWhenCancelled(cts.Token);
        var listeningTask = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask(),
            AbortToken
        );

        try
        {
            // when: a topic the pattern matched goes away, which a pattern subscription expects
            client.ConsumerError(
                new Error(
                    ErrorCode.UnknownTopicOrPart,
                    "payments.old [0]: topic does not exist (Broker: Unknown topic)"
                )
            );
            gate.Grant(2);
            await thirdPoll.Task.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);

            // then: the loop passed its fault check twice after the error and kept polling
            listeningTask.IsCompleted.Should().BeFalse();
        }
        finally
        {
            await cts.CancelAsync();
            await listeningTask.WaitAsync(TimeSpan.FromSeconds(2), AbortToken);
        }
    }

    private static ConsumeResult<string, byte[]> _CreateConsumeResult(long offset)
    {
        return new ConsumeResult<string, byte[]>
        {
            TopicPartitionOffset = new TopicPartitionOffset("orders.created", new Partition(0), new Offset(offset)),
            Message = new Message<string, byte[]> { Value = BitConverter.GetBytes(offset), Headers = _CreateHeaders() },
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
        return stored.GetOrAdd(
            offset,
            static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        );
    }
}

file sealed class CapturingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        Entries.Enqueue((logLevel, formatter(state, exception)));
    }
}
