// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

// ─── Batch consumer ──────────────────────────────────────────────────────────

public sealed record BatchOrder(string Id);

/// <summary>Every batch the projection handled, as the ids of its messages.</summary>
public sealed class BatchOrderLog
{
    private readonly ConcurrentQueue<string[]> _batches = new();

    public IReadOnlyList<string[]> Batches => [.. _batches];

    public void Add(string[] ids) => _batches.Enqueue(ids);
}

/// <summary>Handles orders in batches, failing each order whose id starts with <c>bad</c>.</summary>
public sealed class BatchOrderProjection(BatchOrderLog log) : IConsumeBatch<BatchOrder>
{
    public const string Identity = "tests.messaging-testing.batch-orders";

    public ValueTask ConsumeAsync(ConsumeBatchContext<BatchOrder> context, CancellationToken cancellationToken)
    {
        log.Add([.. context.Messages.Select(static message => message.Message.Id)]);
        foreach (
            var message in context.Messages.Where(static m => m.Message.Id.StartsWith("bad", StringComparison.Ordinal))
        )
        {
            context.Fail(message, new TimeoutException($"order {message.Message.Id} timed out"));
        }

        return ValueTask.CompletedTask;
    }
}

public sealed class BatchOrderModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) =>
        catalog.AddQueueBatchConsumer<BatchOrderProjection, BatchOrder>(
            BatchOrderProjection.Identity,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<BatchOrderProjection>(services)
                    .ConsumeAsync((ConsumeBatchContext<BatchOrder>)context, cancellationToken)
        );
}

/// <summary>
/// The harness observing a batch consumer on a frozen clock: one observation per message of each batch, and flushing a
/// batch that is still gathering instead of waiting out its maximum wait.
/// </summary>
public sealed class BatchConsumerHarnessTests : TestBase
{
    private static readonly DateTimeOffset _Start = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(_Start);
    private readonly BatchOrderLog _log = new();

    [Fact]
    public async Task should_complete_wait_for_consumed_for_every_message_of_a_batch()
    {
        // given
        await using var harness = await _CreateHarnessAsync(maxSize: 3);
        string[] ids = ["o-1", "o-2", "o-3"];

        // when
        foreach (var id in ids)
        {
            await harness.Queue.EnqueueAsync(new BatchOrder(id), AbortToken);
        }

        // then
        foreach (var id in ids)
        {
            var consumed = await harness.WaitForConsumedAsync<BatchOrder>(
                order => string.Equals(order.Id, id, StringComparison.Ordinal),
                cancellationToken: AbortToken
            );
            consumed.Lane.Should().Be(MessageLane.Queue);
            consumed.MessageType.Should().Be<BatchOrder>();
        }

        _log.Batches.Should().ContainSingle().Which.Should().Equal(ids);
        harness.Faulted.Should().BeEmpty();
    }

    [Fact]
    public async Task should_record_a_message_the_handler_failed_as_faulted_and_the_rest_as_consumed()
    {
        // given
        await using var harness = await _CreateHarnessAsync(maxSize: 3);

        // when
        await harness.Queue.EnqueueAsync(new BatchOrder("o-1"), AbortToken);
        await harness.Queue.EnqueueAsync(new BatchOrder("bad-2"), AbortToken);
        await harness.Queue.EnqueueAsync(new BatchOrder("o-3"), AbortToken);

        // then
        var faulted = await harness.WaitForFaultedAsync<BatchOrder>(cancellationToken: AbortToken);
        faulted.Message.Should().BeOfType<BatchOrder>().Which.Id.Should().Be("bad-2");
        faulted.Exception.Should().BeOfType<TimeoutException>().Which.Message.Should().Contain("bad-2");
        await harness.WaitForConsumedAsync<BatchOrder>(
            static order => string.Equals(order.Id, "o-3", StringComparison.Ordinal),
            cancellationToken: AbortToken
        );
        harness
            .Consumed.Select(static message => ((BatchOrder)message.Message).Id)
            .Should()
            .BeEquivalentTo(["o-1", "o-3"]);
        // Each attempt records, as for a single-message consumer: an immediate retry of the failed order records again.
        harness.Faulted.Should().OnlyContain(static message => ((BatchOrder)message.Message).Id == "bad-2");
    }

    [Fact]
    public async Task should_dispatch_buffered_messages_on_flush_without_the_clock_moving()
    {
        // given: a batch far from full, on a clock that never reaches its maximum wait
        await using var harness = await _CreateHarnessAsync(maxSize: 100);
        await harness.Queue.EnqueueAsync(new BatchOrder("o-1"), AbortToken);
        await harness.Queue.EnqueueAsync(new BatchOrder("o-2"), AbortToken);

        // when
        await harness.FlushBatchesAsync(cancellationToken: AbortToken);

        // then: both ran and settled by the time the flush returned
        harness
            .Consumed.Select(static message => ((BatchOrder)message.Message).Id)
            .Should()
            .BeEquivalentTo(["o-1", "o-2"]);
        _log.Batches.SelectMany(static batch => batch).Should().BeEquivalentTo(["o-1", "o-2"]);
        _clock.GetUtcNow().Should().Be(_Start);
    }

    [Fact]
    public async Task should_reset_without_the_clock_moving_while_a_batch_is_still_gathering()
    {
        // given
        await using var harness = await _CreateHarnessAsync(maxSize: 100);
        await harness.Queue.EnqueueAsync(new BatchOrder("o-1"), AbortToken);
        await harness.Queue.EnqueueAsync(new BatchOrder("o-2"), AbortToken);

        // when
        await harness.ResetAsync(cancellationToken: AbortToken);

        // then: the buffered messages ran instead of holding the reset until its timeout, and the round is cleared
        _log.Batches.SelectMany(static batch => batch).Should().BeEquivalentTo(["o-1", "o-2"]);
        harness.Consumed.Should().BeEmpty();
        harness.Published.Should().BeEmpty();
        _clock.GetUtcNow().Should().Be(_Start);
    }

    private Task<MessagingTestHarness> _CreateHarnessAsync(int maxSize)
    {
        return MessagingTestHarness.CreateAsync(
            services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton(_log);
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message<BatchOrder>("tests.messaging-testing.batch-order");
                    messaging.AddModule<BatchOrderModule>();
                });
                services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    setup.Tune(
                        BatchOrderProjection.Identity,
                        consumer => consumer.Batch(maxSize, TimeSpan.FromSeconds(1))
                    );
                });
            },
            AbortToken
        );
    }
}
