// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Redis;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using StackExchange.Redis;

namespace Tests;

/// <summary>
/// The delivery budget against a real Redis server: the group's own delivery counter decides when an entry is given up
/// on, after a claim and after a restarted consumer re-reads its own pending entries.
/// </summary>
[Collection<RedisMessagingFixture>]
public sealed class RedisDeliveryBudgetTests(RedisMessagingFixture fixture) : TestBase
{
    [Fact]
    public async Task should_acknowledge_report_and_keep_readable_an_entry_whose_builder_keeps_failing()
    {
        // given
        var (destination, stream) = _NewQueue();
        var database = (await fixture.GetAdminConnectionAsync()).GetDatabase();
        var attempts = 0;
        var reports = new ConcurrentQueue<RedisMessagingOptions.ConsumeErrorContext>();
        var exhausted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var session = await fixture.CreateSessionAsync(
            MessageLane.Queue,
            destination,
            destination,
            AbortToken,
            onConsumeError: context =>
            {
                reports.Enqueue(context);
                if (_IsExhaustion(context))
                {
                    exhausted.TrySetResult();
                }

                return Task.CompletedTask;
            },
            configure: options =>
            {
                options.MaxDeliveryCount = 3;
                options.CustomHeadersBuilder = (_, _) =>
                {
                    Interlocked.Increment(ref attempts);
                    throw new TimeoutException("The header lookup timed out.");
                };
            }
        );
        await session.StartAsync(cancellationToken: AbortToken);

        // when
        (await session.PublishAsync(_Message(destination), AbortToken))
            .Succeeded.Should()
            .BeTrue();
        await exhausted.Task.Bounded(TimeSpan.FromSeconds(60));

        // then: three deliveries, then the entry is settled and reported once, yet still in the stream
        Volatile.Read(ref attempts).Should().Be(3);
        var report = reports.Where(_IsExhaustion).Should().ContainSingle().Which;
        var entryId = report.Entry!.Value.Id;
        (await database.StreamPendingAsync(stream, destination)).PendingMessageCount.Should().Be(0);
        (await database.StreamRangeAsync(stream, entryId, entryId)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_keep_redelivering_an_entry_whose_builder_keeps_failing_without_a_budget()
    {
        // given
        var (destination, stream) = _NewQueue();
        var database = (await fixture.GetAdminConnectionAsync()).GetDatabase();
        var attempts = 0;
        var fifthAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var session = await fixture.CreateSessionAsync(
            MessageLane.Queue,
            destination,
            destination,
            AbortToken,
            configure: options =>
            {
                options.MaxDeliveryCount = null;
                options.CustomHeadersBuilder = (_, _) =>
                {
                    if (Interlocked.Increment(ref attempts) >= 5)
                    {
                        fifthAttempt.TrySetResult();
                    }

                    throw new TimeoutException("The header lookup timed out.");
                };
            }
        );
        await session.StartAsync(cancellationToken: AbortToken);

        // when
        (await session.PublishAsync(_Message(destination), AbortToken))
            .Succeeded.Should()
            .BeTrue();
        await fifthAttempt.Task.Bounded(TimeSpan.FromSeconds(60));

        // then: past any default budget, the entry is still pending for the next claim
        (await database.StreamPendingAsync(stream, destination))
            .PendingMessageCount.Should()
            .Be(1);
    }

    [Fact]
    public async Task should_give_up_on_its_own_pending_entries_at_the_budget_when_restarted()
    {
        // given: before a restart, this machine's first consumer slot was handed three entries twice each
        var (destination, stream) = _NewQueue();
        var database = (await fixture.GetAdminConnectionAsync()).GetDatabase();
        var consumer = $"{destination}:{Environment.MachineName}:0";
        await database.StreamCreateConsumerGroupAsync(stream, destination, StreamPosition.NewMessages);

        for (var i = 0; i < 3; i++)
        {
            await database.StreamAddAsync(stream, _Message(destination).AsStreamEntries());
        }

        var read = await database.StreamReadGroupAsync(stream, destination, consumer, StreamPosition.NewMessages);
        foreach (var entry in read)
        {
            await database.ExecuteAsync("XCLAIM", stream, destination, consumer, 0, entry.Id, "RETRYCOUNT", 2);
        }

        var reports = new ConcurrentQueue<RedisMessagingOptions.ConsumeErrorContext>();
        var exhaustedCount = 0;
        var allExhausted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A claim this late never fires during the test, and a batch of two makes the startup read take two reads,
        // the first of them made only of exhausted entries.
        await using var session = await fixture.CreateSessionAsync(
            MessageLane.Queue,
            destination,
            destination,
            AbortToken,
            onConsumeError: context =>
            {
                reports.Enqueue(context);
                if (_IsExhaustion(context) && Interlocked.Increment(ref exhaustedCount) == 3)
                {
                    allExhausted.TrySetResult();
                }

                return Task.CompletedTask;
            },
            configure: options =>
            {
                options.MaxDeliveryCount = 2;
                options.StreamEntriesCount = 2;
                options.PendingClaimMinIdleTime = TimeSpan.FromHours(1);
            }
        );

        // when
        await session.StartAsync(cancellationToken: AbortToken);
        await allExhausted.Task.Bounded(TimeSpan.FromSeconds(30));

        // then: a third hand-out would pass the budget, so none of them reaches the consumer
        reports
            .Where(_IsExhaustion)
            .Select(report => report.Entry!.Value.Id)
            .Should()
            .BeEquivalentTo(read.Select(entry => entry.Id));
        (await session.RemainsEmptyAsync(TimeSpan.FromSeconds(2), AbortToken)).Should().BeTrue();
        (await database.StreamPendingAsync(stream, destination)).PendingMessageCount.Should().Be(0);
    }

    private static bool _IsExhaustion(RedisMessagingOptions.ConsumeErrorContext context) =>
        context.Exception.Message.Contains(nameof(RedisMessagingOptions.MaxDeliveryCount), StringComparison.Ordinal);

    private static (string Destination, string Stream) _NewQueue()
    {
        var destination = $"budget-{Guid.NewGuid():N}";
        return (destination, RedisPhysicalAddress.QueueStream("", destination));
    }

    private static TransportMessage _Message(string destination) =>
        new(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [Headers.MessageId] = Guid.NewGuid().ToString("N"),
                [Headers.MessageName] = destination,
                [Headers.Intent] = nameof(MessageLane.Queue),
            },
            "budget"u8.ToArray()
        );
}
