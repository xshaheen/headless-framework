// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Confluent.Kafka;
using Headless.Messaging.Kafka;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// Every record runs off the poll loop, so a handler of any duration never stops the Consume calls that keep the member
/// in its group. A record that finds every handler slot busy is sought back and the assignment paused until a handler
/// finishes, and that pause composes with the circuit's and a redelivery hold's.
/// </summary>
public sealed class KafkaConsumerClientBackpressureTests : TestBase
{
    private static readonly TopicPartition _Partition = new("orders.created", new Partition(0));
    private static readonly TopicPartition _OtherPartition = new("orders.created", new Partition(1));

    private readonly ConcurrentQueue<long> _handled = new();
    private readonly SemaphoreSlim _handlerEntered = new(0);

    [Fact]
    public async Task should_keep_polling_while_the_only_handler_runs_at_concurrency_one()
    {
        // given: the handler of record 5 blocks
        var log = new FakePartitionLog(_Record(5), _Record(6));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(log, concurrency: 1, release);
        var paused = log.NextPauseAsync(_Partition);

        // when
        await using var listening = new Listening(client);
        await _HandledAsync(1);
        await paused.Bounded();
        await log.PolledAsync(5).Bounded();

        // then: the loop polled on, and record 6 went back instead of running beside record 5
        _handled.Should().Equal(5);
        log.Consumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(x => x.Offset == 6));
        log.IsPaused(_Partition).Should().BeTrue();

        // when: the handler finishes
        release.SetResult();

        // then: the partition resumes and record 6 runs after record 5, in order
        await log.StoredAsync(7).Bounded();
        _handled.Should().Equal(5, 6);
        log.StoredOffsets.Should().Equal(6, 7);
        log.IsPaused(_Partition).Should().BeFalse();
    }

    [Fact]
    public async Task should_pause_the_assignment_while_every_slot_is_busy_at_concurrency_two()
    {
        // given: both handlers block, and records wait on two partitions
        var log = new FakePartitionLog(_Record(5), _Record(6), _Record(7), _Record(8, partition: 1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(log, concurrency: 2, release);
        var paused = log.NextPauseAsync(_OtherPartition);

        // when
        await using var listening = new Listening(client);
        await _HandledAsync(2);
        await paused.Bounded();
        await log.PolledAsync(5).Bounded();

        // then: two records run, the third went back, and the whole assignment is paused
        _handled.Should().BeEquivalentTo([5L, 6L]);
        log.Consumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(x => x.Offset == 7));
        log.IsPaused(_Partition).Should().BeTrue();
        log.IsPaused(_OtherPartition).Should().BeTrue();

        // when
        release.SetResult();

        // then
        await log.StoredAsync(8).Bounded();
        await log.StoredAsync(9).Bounded();
        _handled.Should().BeEquivalentTo([5L, 6L, 7L, 8L]);
    }

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    public async Task should_not_skip_a_rejected_record_when_a_record_fetched_before_the_reject_arrives(
        byte concurrency
    )
    {
        // given: the core rejects record 5 once, and a copy of record 6 fetched before that reject's seek follows it
        var log = new FakePartitionLog(_Record(5));
        var attempts = 0;
        var rejectedHandlerEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(log, concurrency, release: null);
        client.OnMessageCallback = async (_, sender) =>
        {
            var delivery = (KafkaConsumerClient.KafkaDelivery)sender!;
            _handled.Enqueue(delivery.ConsumerResult.Offset.Value);
            _handlerEntered.Release();

            if (Interlocked.Increment(ref attempts) == 1)
            {
                // The core rejects record 5 while Consume is handing out a record 6 it fetched before the seek.
                var staleServed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                log.ServeStale(_Record(6), whileServing: () =>
                {
                    client.RejectAsync(sender, AbortToken).AsTask().GetAwaiter().GetResult();
                    staleServed.TrySetResult();
                });
                await staleServed.Task.Bounded();
                await log.PolledAsync(3).Bounded();
                rejectedHandlerEnded.SetResult();

                return;
            }

            await client.CommitAsync(sender, AbortToken);
        };

        // when
        await using var listening = new Listening(client);
        await log.StoredAsync(6).Bounded();

        // The rejected handler still waits for polls, and at concurrency 2 the replay can finish first. Ending the test
        // then stops the polls, and disposing the client would wait out its whole drain for that handler.
        await rejectedHandlerEnded.Task.Bounded();

        // then: the replay handed record 5 out again, and nothing moved the position past it
        _handled.Should().Equal(5, 5);
        log.Consumer.DidNotReceive().Seek(Arg.Is<TopicPartitionOffset>(x => x.Offset == 6));
        log.StoredOffsets.Should().Equal(6);
    }

    [Fact]
    public async Task should_stay_paused_until_both_the_circuit_closes_and_a_slot_frees_when_the_circuit_closes_first()
    {
        // given: record 6 waits for the only slot, and the circuit opens
        var log = new FakePartitionLog(_Record(5), _Record(6));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(log, concurrency: 1, release);
        var paused = log.NextPauseAsync(_Partition);
        await using var listening = new Listening(client);
        await _HandledAsync(1);
        await paused.Bounded();
        await client.PauseAsync(AbortToken);

        // when: the circuit closes while the handler still runs
        await client.ResumeAsync(AbortToken);
        await log.PolledAsync(3).Bounded();

        // then: the busy slot still holds the partition
        log.IsPaused(_Partition).Should().BeTrue();
        _handled.Should().Equal(5);

        // when
        release.SetResult();

        // then
        await log.StoredAsync(7).Bounded();
        _handled.Should().Equal(5, 6);
    }

    [Fact]
    public async Task should_stay_paused_until_both_the_circuit_closes_and_a_slot_frees_when_the_slot_frees_first()
    {
        // given: record 6 waits for the only slot, and the circuit opens
        var log = new FakePartitionLog(_Record(5), _Record(6));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(log, concurrency: 1, release);
        var paused = log.NextPauseAsync(_Partition);
        await using var listening = new Listening(client);
        await _HandledAsync(1);
        await paused.Bounded();
        await client.PauseAsync(AbortToken);

        // when: the handler finishes while the circuit is open
        release.SetResult();
        await log.StoredAsync(6).Bounded();
        await log.PolledAsync(3).Bounded();

        // then: the circuit still holds the partition
        log.IsPaused(_Partition).Should().BeTrue();
        _handled.Should().Equal(5);

        // when
        await client.ResumeAsync(AbortToken);

        // then
        await log.StoredAsync(7).Bounded();
        _handled.Should().Equal(5, 6);
    }

    [Fact]
    public async Task should_pause_a_partition_assigned_while_every_slot_is_busy_on_its_first_record()
    {
        // given: the only slot is busy, so the assignment is paused
        var log = new FakePartitionLog(_Record(5), _Record(6), _Record(8, partition: 1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(log, concurrency: 1, release);
        client.PartitionsAssigned([_Partition, _OtherPartition]);
        var paused = log.NextPauseAsync(_OtherPartition);
        await using var listening = new Listening(client);
        await _HandledAsync(1);
        await paused.Bounded();

        // when: a rebalance assigns partition 1 again, which librdkafka starts unpaused
        var pausedAgain = log.NextPauseAsync(_OtherPartition);
        client.PartitionsAssigned([_OtherPartition]);
        log.Reassign(_OtherPartition);
        await pausedAgain.Bounded();

        // then: its first record went back instead of taking a slot
        _handled.Should().Equal(5);
        log.Consumer.Received(1).Seek(Arg.Is<TopicPartitionOffset>(x => x.Partition == 1 && x.Offset == 8));

        // when
        release.SetResult();

        // then
        await log.StoredAsync(7).Bounded();
        await log.StoredAsync(9).Bounded();
        _handled.Should().BeEquivalentTo([5L, 6L, 8L]);
    }

    [Theory]
    [InlineData((byte)1)]
    [InlineData((byte)2)]
    public async Task should_keep_consuming_when_a_rejected_record_is_gone_before_its_replay(byte concurrency)
    {
        // given: the core rejects record 5, and compaction removes it before the replay fetches it
        var log = new FakePartitionLog(_Record(5), _Record(6));
        var attempts = 0;
        await using var client = _CreateClient(log, concurrency, release: null);
        client.OnMessageCallback = async (_, sender) =>
        {
            var delivery = (KafkaConsumerClient.KafkaDelivery)sender!;
            _handled.Enqueue(delivery.ConsumerResult.Offset.Value);

            if (delivery.ConsumerResult.Offset == 5 && Interlocked.Increment(ref attempts) == 1)
            {
                log.Remove(_Partition, 5);
                await client.RejectAsync(sender, AbortToken);

                return;
            }

            await client.CommitAsync(sender, AbortToken);
        };

        // when
        await using var listening = new Listening(client);

        // then: record 6 is handled and committed instead of waiting forever for a replay of record 5. At concurrency
        // 2 record 6 also ran before the reject, and the replay from 5 hands it out again (at-least-once).
        await log.StoredAsync(7).Bounded();
        _handled.Count(offset => offset == 5).Should().Be(1);
        _handled.Should().Contain(6);
    }

    [Fact]
    public async Task should_fail_the_listener_when_a_reject_cannot_seek_back()
    {
        // given: the reject's seek fails, and nothing more arrives on the partition
        var log = new FakePartitionLog(_Record(5));
        log.FailNextSeek();
        await using var client = _CreateClient(log, concurrency: 1, release: null);
        client.OnMessageCallback = (_, sender) => client.RejectAsync(sender, AbortToken).AsTask();

        // when
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), stop.Token).AsTask(),
            AbortToken
        );

        // then: the listener fails, so the client is rebuilt and reads the record again from the committed offset
        var listened = async () => await listening.Bounded();
        await listened.Should().ThrowAsync<KafkaException>();
    }

    [Fact]
    public async Task should_fail_the_listener_when_a_freed_slot_cannot_resume_the_assignment()
    {
        // given: record 6 waits for the only slot, so the assignment is paused
        var log = new FakePartitionLog(_Record(5), _Record(6));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(log, concurrency: 1, release);
        var paused = log.NextPauseAsync(_Partition);
        using var stop = new CancellationTokenSource();
        var listening = Task.Run(
            () => client.ListeningAsync(TimeSpan.FromMilliseconds(10), stop.Token).AsTask(),
            AbortToken
        );
        await paused.Bounded();

        // when: the handler finishes and the resume fails
        log.Consumer.When(c => c.Resume(Arg.Any<IEnumerable<TopicPartition>>()))
            .Do(_ => throw new KafkaException(ErrorCode.Local_State));
        release.SetResult();

        // then: nothing else would resume the assignment, so the listener fails instead of polling it paused forever
        var listened = async () => await listening.Bounded();
        await listened.Should().ThrowAsync<KafkaException>();
    }

    /// <summary>Completes once <paramref name="count"/> handlers have started in total.</summary>
    private async Task _HandledAsync(int count)
    {
        while (_handled.Count < count)
        {
            await _handlerEntered.WaitAsync(AbortToken).Bounded();
        }
    }

    private KafkaConsumerClient _CreateClient(FakePartitionLog log, byte concurrency, TaskCompletionSource? release)
    {
        var client = new KafkaConsumerClient(
            "test-group",
            concurrency,
            Options.Create(new KafkaMessagingOptions { Servers = "localhost:9092" }),
            new ServiceCollection().BuildServiceProvider(),
            consumerConfig: null,
            consumerFactory: _ => log.Consumer,
            adminClientFactory: null,
            provisionsTopology: false
        );

        client.OnMessageCallback = async (_, sender) =>
        {
            var delivery = (KafkaConsumerClient.KafkaDelivery)sender!;
            _handled.Enqueue(delivery.ConsumerResult.Offset.Value);
            _handlerEntered.Release();

            if (release is not null)
            {
                await release.Task.Bounded();
            }

            await client.CommitAsync(sender, AbortToken);
        };

        return client;
    }

    private static ConsumeResult<string, byte[]> _Record(long offset, int partition = 0) =>
        new()
        {
            TopicPartitionOffset = new TopicPartitionOffset(
                "orders.created",
                new Partition(partition),
                new Offset(offset)
            ),
            Message = new Message<string, byte[]>
            {
                Value = BitConverter.GetBytes(offset),
                Headers =
                [
                    new Header(
                        Headless.Messaging.Headers.MessageId,
                        Encoding.UTF8.GetBytes($"msg-{partition}-{offset}")
                    ),
                    new Header(Headless.Messaging.Headers.MessageName, "TestEvent"u8.ToArray()),
                ],
            },
        };

    /// <summary>Runs the poll loop off the test thread, as the consumer register does, until disposed.</summary>
    private sealed class Listening : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();

        public Listening(KafkaConsumerClient client)
        {
            Task = Task.Run(() => client.ListeningAsync(TimeSpan.FromMilliseconds(10), _stop.Token).AsTask());
        }

        public Task Task { get; }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await Task.Bounded();
            _stop.Dispose();
        }
    }
}
