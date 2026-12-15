// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Confluent.Kafka;
using Headless.Messaging;
using Headless.Messaging.Kafka;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// The delivery budget of the Kafka consumer: a record the transport itself fails waits out a redelivery delay with only
/// its partition paused, and once it has failed <see cref="KafkaMessagingOptions.MaxDeliveryCount"/> times its offset is
/// committed through the same watermark a handled record's is.
/// </summary>
public sealed class KafkaConsumerClientDeliveryBudgetTests : TestBase
{
    // The redelivery delay never exceeds 30 seconds, so stepping the clock past it always ends a hold.
    private static readonly TimeSpan _PastAnyRedeliveryDelay = TimeSpan.FromSeconds(31);

    private static readonly TopicPartition _Partition = new("orders.created", new Partition(0));

    private readonly FakeTimeProvider _clock = new();
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly List<(string Fragment, int Count, TaskCompletionSource Signal)> _logWaiters = [];

    [Theory]
    [InlineData((byte)1, false)]
    [InlineData((byte)2, false)]
    [InlineData((byte)1, true)]
    [InlineData((byte)2, true)]
    public async Task should_commit_a_record_that_keeps_failing_once_it_reaches_the_budget(
        byte concurrency,
        bool callbackThrows
    )
    {
        // given
        var log = new FakePartitionLog(_Record(5));
        var attempts = 0;
        await using var client = _CreateClient(
            log,
            concurrency,
            options =>
            {
                options.MaxDeliveryCount = 3;
                options.CustomHeadersBuilder = (_, _) =>
                {
                    if (callbackThrows)
                    {
                        return [];
                    }

                    Interlocked.Increment(ref attempts);
                    throw new TimeoutException("The header lookup timed out.");
                };
            }
        );
        client.OnMessageCallback = (_, _) =>
        {
            Interlocked.Increment(ref attempts);
            throw new InvalidOperationException("callback failure");
        };
        // when: two failures wait out their delays, and the third reaches the budget
        await using var listening = new Listening(client);
        await _FailedAsync(1).Bounded();
        _clock.Advance(_PastAnyRedeliveryDelay);
        await _FailedAsync(2).Bounded();
        var exhausted = _LoggedAsync("reaching MaxDeliveryCount");
        _clock.Advance(_PastAnyRedeliveryDelay);
        await log.StoredAsync(6).Bounded();
        await exhausted.Bounded();

        // then
        Volatile.Read(ref attempts).Should().Be(3);
        log.StoredOffsets.Should().Equal(6);

        // Each redelivery sought back to the record; a redelivery that met the failed handler's busy slot seeks again.
        log.Consumer.ReceivedCalls()
            .Count(call =>
                string.Equals(
                    call.GetMethodInfo().Name,
                    nameof(IConsumer<string, byte[]>.Seek),
                    StringComparison.Ordinal
                ) && call.GetArguments()[0] is TopicPartitionOffset { Offset.Value: 5 }
            )
            .Should()
            .BeGreaterThanOrEqualTo(2);
        _logs
            .Should()
            .ContainSingle(reason => reason.Contains("reaching MaxDeliveryCount", StringComparison.Ordinal))
            .Which.Should()
            .Contain("@5")
            .And.Contain("failed 3 times");
        listening.Task.IsCompleted.Should().BeFalse("a record past its budget does not end the listener");
    }

    [Fact]
    public async Task should_keep_only_the_failing_partition_paused_until_its_redelivery_delay_passes()
    {
        // given: the builder fails the first copy of the record on partition 0 only
        var otherPartition = new TopicPartition("orders.created", new Partition(1));
        var log = new FakePartitionLog(_Record(5), _Record(8, partition: 1));
        var builderCalls = 0;
        var redelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(
            log,
            options =>
                options.CustomHeadersBuilder = (record, _) =>
                {
                    if (record.Partition == 0 && Interlocked.Increment(ref builderCalls) == 1)
                    {
                        throw new TimeoutException("The header lookup timed out.");
                    }

                    if (record.Partition == 0)
                    {
                        redelivered.TrySetResult();
                    }

                    return [];
                }
        );
        client.OnMessageCallback = (_, sender) => client.CommitAsync(sender, AbortToken).AsTask();
        var hold = log.NextPauseAsync(_Partition);

        // when: the poll loop runs on while the clock stands still
        await using var listening = new Listening(client);
        await hold.Bounded();
        await log.StoredAsync(9).Bounded();
        await log.PolledAsync(3).Bounded();

        // then: the other partition was handled, and the failing one waits
        log.IsPaused(_Partition).Should().BeTrue();
        log.IsPaused(otherPartition).Should().BeFalse();
        Volatile.Read(ref builderCalls).Should().Be(1);

        // when: the delay passes
        _clock.Advance(_PastAnyRedeliveryDelay);

        // then: the record is fetched again and handled
        await redelivered.Task.Bounded();
        await log.StoredAsync(6).Bounded();
        log.IsPaused(_Partition).Should().BeFalse();
        _logs
            .Should()
            .ContainSingle(reason =>
                reason.Contains("failed 1 times and is redelivered after", StringComparison.Ordinal)
            );
    }

    [Fact]
    public async Task should_not_spend_the_budget_on_deliveries_the_core_rejects()
    {
        // given: a budget of one delivery, and a core that rejects the record three times before handling it
        var log = new FakePartitionLog(_Record(5));
        var attempts = 0;
        await using var client = _CreateClient(log, options => options.MaxDeliveryCount = 1);
        client.OnMessageCallback = (_, sender) =>
            Interlocked.Increment(ref attempts) <= 3
                ? client.RejectAsync(sender, AbortToken).AsTask()
                : client.CommitAsync(sender, AbortToken).AsTask();

        // when
        await using var listening = new Listening(client);
        await log.StoredAsync(6).Bounded();

        // then: every reject was redelivered without a redelivery delay, and the record was handled, not given up on
        Volatile.Read(ref attempts).Should().Be(4);
        _logs.Should().NotContain(reason => reason.Contains("is redelivered after", StringComparison.Ordinal));
        _logs.Should().NotContain(reason => reason.Contains("MaxDeliveryCount", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_count_from_one_again_after_the_partition_is_assigned_again()
    {
        // given: a record whose builder always fails has failed twice on this consumer
        var log = new FakePartitionLog(_Record(5));
        await using var client = _CreateClient(
            log,
            options =>
            {
                options.MaxDeliveryCount = 3;
                options.CustomHeadersBuilder = (_, _) => throw new TimeoutException("The header lookup timed out.");
            }
        );
        client.OnMessageCallback = (_, _) => Task.CompletedTask;
        client.PartitionsAssigned([_Partition]);
        await using var listening = new Listening(client);
        await _FailedAsync(1).Bounded();
        _clock.Advance(_PastAnyRedeliveryDelay);
        await _FailedAsync(2).Bounded();

        // when: a rebalance takes the partition away and hands it back, with its redelivery delay still running
        var firstFailureAgain = _LoggedAsync("failed 1 times", count: 2);
        client.PartitionsRevoked([new TopicPartitionOffset(_Partition, new Offset(5))]);
        client.PartitionsAssigned([_Partition]);
        log.Reassign(_Partition);
        await firstFailureAgain.Bounded();

        // then: the reassigned partition fetched at once, and its first failure is counted as the first again
        log.StoredOffsets.Should().BeEmpty();
        _logs.Where(reason => reason.Contains("failed 1 times", StringComparison.Ordinal)).Should().HaveCount(2);
        _logs.Should().NotContain(reason => reason.Contains("failed 3 times", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_not_commit_past_a_lower_record_in_flight_when_a_record_reaches_the_budget()
    {
        // given: record 5 is still being handled when record 6 fails its only allowed delivery
        var log = new FakePartitionLog(_Record(5), _Record(6));
        var exhausted = _LoggedAsync("reaching MaxDeliveryCount");
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(
            log,
            concurrency: 2,
            options =>
            {
                options.MaxDeliveryCount = 1;
                options.CustomHeadersBuilder = (record, _) =>
                    record.Offset == 6 ? throw new TimeoutException("The header lookup timed out.") : [];
            }
        );
        client.OnMessageCallback = async (_, sender) =>
        {
            await releaseFirst.Task.Bounded();
            await client.CommitAsync(sender, AbortToken);
        };

        // when
        await using var listening = new Listening(client);
        await exhausted.Bounded();

        // then: nothing is stored while record 5 is in flight
        log.StoredOffsets.Should().BeEmpty();

        // when: record 5 is handled
        releaseFirst.SetResult();
        await log.StoredAsync(7).Bounded();

        // then: one store covers both records
        log.StoredOffsets.Should().Equal(7);
    }

    [Fact]
    public async Task should_not_skip_the_failed_record_when_a_record_fetched_before_its_hold_arrives()
    {
        // given: records 5 and 6 are handled concurrently, and record 5's builder fails once
        var log = new FakePartitionLog(_Record(5), _Record(6));
        var callsForFive = 0;
        var retriedFive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(
            log,
            concurrency: 2,
            options =>
                options.CustomHeadersBuilder = (record, _) =>
                {
                    if (record.Offset != 5)
                    {
                        return [];
                    }

                    if (Interlocked.Increment(ref callsForFive) == 1)
                    {
                        throw new TimeoutException("The header lookup timed out.");
                    }

                    retriedFive.TrySetResult();
                    return [];
                }
        );
        client.OnMessageCallback = (_, sender) => client.CommitAsync(sender, AbortToken).AsTask();
        var hold = log.NextPauseAsync(_Partition);
        await using var listening = new Listening(client);
        await hold.Bounded();

        // when: a copy of record 6 fetched before the hold paused the partition reaches the poll loop
        log.ServeStale(_Record(6));
        await log.PolledAsync(3).Bounded();
        _clock.Advance(_PastAnyRedeliveryDelay);

        // then: the partition replays from record 5, so both records are handled and committed
        await retriedFive.Task.Bounded();
        await log.StoredAsync(7).Bounded();
        log.Consumer.DidNotReceive().Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 6));
    }

    [Fact]
    public async Task should_count_a_handled_record_from_one_again_when_it_is_delivered_again()
    {
        // given: record 5 failed once, then was handled and committed
        var log = new FakePartitionLog(_Record(5));
        var builderCalls = 0;
        await using var client = _CreateClient(
            log,
            options =>
                options.CustomHeadersBuilder = (_, _) =>
                    Interlocked.Increment(ref builderCalls) is 1 or 3
                        ? throw new TimeoutException("The header lookup timed out.")
                        : []
        );
        client.OnMessageCallback = (_, sender) => client.CommitAsync(sender, AbortToken).AsTask();
        var hold = log.NextPauseAsync(_Partition);
        await using var listening = new Listening(client);
        await hold.Bounded();
        _clock.Advance(_PastAnyRedeliveryDelay);
        await log.StoredAsync(6).Bounded();

        // when: the record is delivered again, as after an offset reset, and fails
        var secondFailure = _LoggedAsync("is redelivered after", count: 2);
        log.Consumer.Seek(new TopicPartitionOffset(_Partition, new Offset(5)));
        await secondFailure.Bounded();

        // then: the commit cleared its count, so this failure is its first again
        _logs
            .Where(reason => reason.Contains("is redelivered after", StringComparison.Ordinal))
            .Should()
            .AllSatisfy(reason => reason.Should().Contain("failed 1 times"));
    }

    [Fact]
    public async Task should_redeliver_without_limit_when_the_budget_is_off()
    {
        // given
        var log = new FakePartitionLog(_Record(5));
        var attempts = 0;
        await using var client = _CreateClient(
            log,
            options =>
            {
                options.MaxDeliveryCount = null;
                options.CustomHeadersBuilder = (_, _) =>
                {
                    Interlocked.Increment(ref attempts);
                    throw new TimeoutException("The header lookup timed out.");
                };
            }
        );
        client.OnMessageCallback = (_, _) => Task.CompletedTask;
        await using var listening = new Listening(client);

        // when: the record fails well past the default budget
        for (var failures = 1; failures <= 12; failures++)
        {
            await _FailedAsync(failures).Bounded();
            _clock.Advance(_PastAnyRedeliveryDelay);
        }

        await _FailedAsync(13).Bounded();

        // then
        Volatile.Read(ref attempts).Should().Be(13);
        log.StoredOffsets.Should().BeEmpty();
        _logs.Should().NotContain(reason => reason.Contains("MaxDeliveryCount", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_keep_a_partition_paused_when_its_delay_ends_while_the_circuit_is_open()
    {
        // given: a record waits out its redelivery delay, and the circuit opens
        await using var client = _CreateFailingOnce(out var log, out var redelivered);
        var hold = log.NextPauseAsync(_Partition);
        await using var listening = new Listening(client);
        await hold.Bounded();
        await client.PauseAsync(AbortToken);

        // when: the delay ends before the circuit closes
        _clock.Advance(_PastAnyRedeliveryDelay);
        await log.PolledAsync(3).Bounded();

        // then: the circuit still holds the partition
        log.IsPaused(_Partition).Should().BeTrue();
        redelivered.Task.IsCompleted.Should().BeFalse();

        // when
        await client.ResumeAsync(AbortToken);

        // then
        await redelivered.Task.Bounded();
    }

    [Fact]
    public async Task should_keep_a_partition_paused_for_its_delay_when_the_circuit_closes_first()
    {
        // given: a record waits out its redelivery delay, and the circuit opens
        await using var client = _CreateFailingOnce(out var log, out var redelivered);
        var hold = log.NextPauseAsync(_Partition);
        await using var listening = new Listening(client);
        await hold.Bounded();
        await client.PauseAsync(AbortToken);

        // when: the circuit closes before the delay ends
        await client.ResumeAsync(AbortToken);
        await log.PolledAsync(3).Bounded();

        // then: the redelivery delay still holds the partition
        log.IsPaused(_Partition).Should().BeTrue();
        redelivered.Task.IsCompleted.Should().BeFalse();

        // when
        _clock.Advance(_PastAnyRedeliveryDelay);

        // then
        await redelivered.Task.Bounded();
    }

    // A failure's log line, not a pause of its partition, marks it: a redelivery that finds the failed handler still
    // holding its slot is paused again for backpressure before it runs.
    private Task _FailedAsync(int count) => _LoggedAsync("is redelivered after", count);

    /// <summary>Completes once <paramref name="count"/> logged reasons contain <paramref name="fragment"/>.</summary>
    private Task _LoggedAsync(string fragment, int count = 1)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_logWaiters)
        {
            _logWaiters.Add((fragment, count, signal));
        }

        _SignalLogWaiters();
        return signal.Task;
    }

    private void _OnLog(string reason)
    {
        _logs.Enqueue(reason);
        _SignalLogWaiters();
    }

    private void _SignalLogWaiters()
    {
        lock (_logWaiters)
        {
            foreach (var (fragment, count, signal) in _logWaiters)
            {
                var matches = 0;
                foreach (var reason in _logs)
                {
                    if (reason.Contains(fragment, StringComparison.Ordinal))
                    {
                        matches++;
                    }
                }

                if (matches >= count)
                {
                    signal.TrySetResult();
                }
            }
        }
    }

    private KafkaConsumerClient _CreateFailingOnce(out FakePartitionLog log, out TaskCompletionSource redelivered)
    {
        log = new FakePartitionLog(_Record(5));
        var builderCalls = 0;
        var redeliveredSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        redelivered = redeliveredSignal;
        var client = _CreateClient(
            log,
            options =>
                options.CustomHeadersBuilder = (_, _) =>
                {
                    if (Interlocked.Increment(ref builderCalls) == 1)
                    {
                        throw new TimeoutException("The header lookup timed out.");
                    }

                    redeliveredSignal.TrySetResult();
                    return [];
                }
        );
        client.OnMessageCallback = (_, _) => Task.CompletedTask;

        return client;
    }

    private KafkaConsumerClient _CreateClient(FakePartitionLog log, Action<KafkaMessagingOptions> configure) =>
        _CreateClient(log, concurrency: 1, configure);

    private KafkaConsumerClient _CreateClient(
        FakePartitionLog log,
        byte concurrency,
        Action<KafkaMessagingOptions> configure
    )
    {
        var options = new KafkaMessagingOptions { Servers = "localhost:9092" };
        configure(options);
        var services = new ServiceCollection()
            .AddKeyedSingleton<TimeProvider>(MessagingOptions.BackoffClockServiceKey, _clock)
            .BuildServiceProvider();

        return new KafkaConsumerClient(
            "test-group",
            concurrency,
            Options.Create(options),
            services,
            consumerConfig: null,
            consumerFactory: _ => log.Consumer,
            adminClientFactory: null,
            provisionsTopology: false
        )
        {
            OnLogCallback = args => _OnLog(args.Reason ?? ""),
        };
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
