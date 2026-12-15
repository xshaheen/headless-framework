// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Confluent.Kafka;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// librdkafka evicts a member that does not call <c>Consume</c> for <c>max.poll.interval.ms</c>, whether or not its
/// partitions are paused. These tests hold a consumer busy or paused for longer than that against a real broker and
/// check that it keeps its partitions.
/// </summary>
[Collection("Kafka")]
public sealed class KafkaMaxPollIntervalTests(KafkaFixture fixture) : TestBase
{
    // librdkafka rejects a max.poll.interval.ms below session.timeout.ms, and the broker rejects a session timeout below
    // its group.min.session.timeout.ms, 6 s by default.
    private const string _SessionTimeoutMs = "6000";
    private const string _MaxPollIntervalMs = "10000";

    // Half again the poll interval, so a consumer that stopped polling for this long is evicted.
    private static readonly TimeSpan _PastMaxPollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _Wait = TimeSpan.FromSeconds(60);

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    public async Task should_keep_its_partitions_while_every_handler_runs_past_max_poll_interval(byte concurrency)
    {
        // given: the first record in each slot runs for longer than max.poll.interval.ms, and one more record waits
        await using var session = await _StartAsync(concurrency);
        session.HandlerDuration = offset => offset < concurrency ? _PastMaxPollInterval : TimeSpan.Zero;

        // when
        for (var i = 0; i <= concurrency; i++)
        {
            await session.ProduceAsync();
        }

        // then: every record ran once, and the group never took the partition away
        await session.HandledAsync(concurrency + 1);
        session.Handled.Should().BeEquivalentTo(Enumerable.Range(0, concurrency + 1).Select(offset => (long)offset));
        session.Revoked.Should().BeEmpty();
        session.Lost.Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_its_partitions_while_the_circuit_stays_open_past_max_poll_interval()
    {
        // given: a consumer that holds its partition
        await using var session = await _StartAsync(concurrency: 1);
        await session.ProduceAsync();
        await session.HandledAsync(1);

        // when: the circuit stays open for longer than max.poll.interval.ms while a record waits
        await session.Client.PauseAsync(AbortToken);
        await session.ProduceAsync();
        // real-wait: the test proves the member survives a pause longer than the broker's real max.poll.interval.ms.
        await Task.Delay(_PastMaxPollInterval, AbortToken);
        session.Handled.Should().Equal(0);
        await session.Client.ResumeAsync(AbortToken);

        // then
        await session.HandledAsync(2);
        session.Handled.Should().Equal(0, 1);
        session.Revoked.Should().BeEmpty();
        session.Lost.Should().BeEmpty();
    }

    private async Task<Session> _StartAsync(byte concurrency)
    {
        var topic = $"max-poll-{Guid.NewGuid():N}";
        var options = new KafkaMessagingOptions
        {
            Servers = fixture.ConnectionString,
            TopicOptions = { NumPartitions = 1, ReplicationFactor = 1 },
        };
        options.MainConfig["session.timeout.ms"] = _SessionTimeoutMs;
        options.MainConfig["max.poll.interval.ms"] = _MaxPollIntervalMs;
        await KafkaFixture.CreateTopicAsync(topic, options, AbortToken);

        var session = new Session(topic, fixture.ConnectionString, concurrency, options);
        await session.StartAsync();

        return session;
    }

    /// <summary>
    /// A consumer client on a real consumer whose rebalance callbacks are recorded, with a producer for its topic.
    /// </summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly string _topic;
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
        private readonly IProducer<string, byte[]> _producer;
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentQueue<long> _handled = new();
        private readonly SemaphoreSlim _handledSignal = new(0);
        private readonly TaskCompletionSource _everySlotBusy = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _concurrency;
        private int _longHandlers;
        private Task? _listening;

        public Session(string topic, string servers, byte concurrency, KafkaMessagingOptions options)
        {
            _topic = topic;
            _concurrency = concurrency;
            _producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = servers }).Build();
            Client = new KafkaConsumerClient(
                $"group-{Guid.NewGuid():N}",
                concurrency,
                Options.Create(options),
                _services,
                consumerFactory: config =>
                    new ConsumerBuilder<string, byte[]>(config)
                        .SetPartitionsAssignedHandler((_, partitions) => Client!.PartitionsAssigned(partitions))
                        .SetPartitionsRevokedHandler(
                            (_, partitions) =>
                            {
                                foreach (var partition in partitions)
                                {
                                    Revoked.Enqueue(partition.TopicPartition);
                                }

                                Client!.PartitionsRevoked(partitions);
                            }
                        )
                        .SetPartitionsLostHandler(
                            (_, partitions) =>
                            {
                                foreach (var partition in partitions)
                                {
                                    Lost.Enqueue(partition.TopicPartition);
                                }

                                Client!.PartitionsLost(partitions);
                            }
                        )
                        .Build()
            )
            {
                OnMessageCallback = _HandleAsync,
            };
        }

        public KafkaConsumerClient Client { get; }

        public Func<long, TimeSpan> HandlerDuration { get; set; } = _ => TimeSpan.Zero;

        public ConcurrentQueue<TopicPartition> Revoked { get; } = new();

        public ConcurrentQueue<TopicPartition> Lost { get; } = new();

        public IReadOnlyCollection<long> Handled => [.. _handled];

        public async Task StartAsync()
        {
            var topics = await Client.FetchMessageNamesAsync([_topic], AbortToken);
            await Client.SubscribeAsync(topics, AbortToken);
            _listening = Task.Run(
                () => Client.ListeningAsync(TimeSpan.FromMilliseconds(100), _stop.Token).AsTask(),
                AbortToken
            );
            await Client.WaitUntilReadyAsync(AbortToken).AsTask().WaitAsync(_Wait, AbortToken);
        }

        public Task ProduceAsync() =>
            _producer.ProduceAsync(
                _topic,
                new Message<string, byte[]>
                {
                    Key = "key",
                    Value = [1],
                    Headers =
                    [
                        new Header(Headless.Messaging.Headers.MessageId, Encoding.UTF8.GetBytes($"{Guid.NewGuid():N}")),
                        new Header(Headless.Messaging.Headers.MessageName, Encoding.UTF8.GetBytes(_topic)),
                    ],
                },
                AbortToken
            );

        /// <summary>Completes once <paramref name="count"/> records have been handled in total.</summary>
        public async Task HandledAsync(int count)
        {
            while (_handled.Count < count)
            {
                (await _handledSignal.WaitAsync(_Wait, AbortToken))
                    .Should()
                    .BeTrue($"{count} records should be handled, but {_handled.Count} were");
            }
        }

        private async Task _HandleAsync(TransportMessage _, object? sender)
        {
            var delivery = (KafkaConsumerClient.KafkaDelivery)sender!;
            var offset = delivery.ConsumerResult.Offset.Value;
            var duration = HandlerDuration(offset);

            if (duration > TimeSpan.Zero)
            {
                // The long handlers start their wait together, so every slot stays busy for the whole duration.
                if (Interlocked.Increment(ref _longHandlers) == _concurrency)
                {
                    _everySlotBusy.TrySetResult();
                }

                await _everySlotBusy.Task.WaitAsync(_Wait, AbortToken);

                // real-wait: a handler that really outlives the broker's max.poll.interval.ms is the behavior under test.
                await Task.Delay(duration, AbortToken);
            }

            await Client.CommitAsync(sender, AbortToken);
            _handled.Enqueue(offset);
            _handledSignal.Release();
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);

            if (_listening is not null)
            {
                await _listening.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
            }

            _producer.Dispose();
            _stop.Dispose();
            _handledSignal.Dispose();
            await _services.DisposeAsync();
        }
    }
}
