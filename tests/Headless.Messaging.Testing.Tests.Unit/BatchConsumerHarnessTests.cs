// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using Headless.Messaging;
using Headless.Messaging.Testing;
using Headless.Messaging.Transport;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

// ─── Batch consumer ──────────────────────────────────────────────────────────

public sealed record BatchOrder(string Id)
{
    public static readonly SignalTopic<BatchOrder> Topic = new("tests.messaging-testing.batch-order");
}

/// <summary>Every batch the projection handled, as the ids of its messages.</summary>
public sealed class BatchOrderLog
{
    private readonly ConcurrentQueue<string[]> _batches = new();

    public IReadOnlyList<string[]> Batches => [.. _batches];

    public void Add(string[] ids) => _batches.Enqueue(ids);
}

/// <summary>
/// Handles orders in batches, failing each order whose id starts with <c>bad</c> with an exception and each whose id
/// starts with <c>closed</c> with an error.
/// </summary>
public sealed class BatchOrderProjection(BatchOrderLog log) : IConsumeBatch<BatchOrder>
{
    public const string Identity = "tests.messaging-testing.batch-orders";

    public ValueTask<Result> ConsumeAsync(ConsumeBatchContext<BatchOrder> context, CancellationToken cancellationToken)
    {
        log.Add([.. context.Messages.Select(static message => message.Message.Id)]);
        foreach (
            var message in context.Messages.Where(static m => m.Message.Id.StartsWith("bad", StringComparison.Ordinal))
        )
        {
            context.Fail(message, new TimeoutException($"order {message.Message.Id} timed out"));
        }

        foreach (
            var message in context.Messages.Where(static m =>
                m.Message.Id.StartsWith("closed", StringComparison.Ordinal)
            )
        )
        {
            context.Fail(message, Error.Conflict("order:closed", "The order is closed."));
        }

        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class BatchOrderModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(BatchOrder.Topic);

        catalog.AddQueueBatchConsumer<BatchOrderProjection, BatchOrder>(
            BatchOrderProjection.Identity,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<BatchOrderProjection>(services)
                    .ConsumeAsync((ConsumeBatchContext<BatchOrder>)context, cancellationToken)
        );
    }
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
            await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder(id), AbortToken);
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
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-1"), AbortToken);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("bad-2"), AbortToken);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-3"), AbortToken);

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
    public async Task should_record_a_message_the_handler_failed_with_an_error_as_faulted_once()
    {
        // given
        await using var harness = await _CreateHarnessAsync(maxSize: 2);

        // when
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("closed-1"), AbortToken);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-2"), AbortToken);

        // then: a business error is not retried, so it records once
        var faulted = await harness.WaitForFaultedAsync<BatchOrder>(cancellationToken: AbortToken);
        faulted.Exception.Should().BeOfType<ConflictException>().Which.Message.Should().Contain("The order is closed.");
        await harness.WaitForInboxStatusAsync<BatchOrder>(StatusName.Failed, cancellationToken: AbortToken);
        harness.Faulted.Should().ContainSingle();
        harness.Consumed.Should().ContainSingle();
    }

    [Fact]
    public async Task should_dispatch_buffered_messages_on_flush_without_the_clock_moving()
    {
        // given: a batch far from full, on a clock that never reaches its maximum wait
        await using var harness = await _CreateHarnessAsync(maxSize: 100);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-1"), AbortToken);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-2"), AbortToken);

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
    public async Task should_not_return_from_flush_while_the_transport_holds_a_message_no_consumer_has_taken_in()
    {
        // given: the transport handed o-1 to the consumer, whose received row is not stored yet, while its published row
        // already reads Succeeded, so no storage row says it is still in flight
        var gate = new ReceiveGate();
        await using var harness = await _CreateHarnessAsync(maxSize: 100, gate: gate);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-1"), AbortToken);
        await gate.Entered.WaitAsync(AbortToken);
        await harness.WaitForOutboxStatusAsync<BatchOrder>(StatusName.Succeeded, cancellationToken: AbortToken);

        try
        {
            // when
            var flush = () => harness.FlushBatchesAsync(TimeSpan.FromMilliseconds(200), AbortToken);

            // then: it waits for the held message instead of reading the storage as idle
            await flush
                .Should()
                .ThrowAsync<TimeoutException>()
                .WithMessage("*FlushBatchesAsync*transport message*no consumer has taken in*");
        }
        finally
        {
            gate.Release();
        }

        // and once the consumer takes it in, the flush runs it
        await harness.FlushBatchesAsync(cancellationToken: AbortToken);
        harness.Consumed.Select(static message => ((BatchOrder)message.Message).Id).Should().Equal("o-1");
    }

    [Fact]
    public async Task should_reset_without_the_clock_moving_while_a_batch_is_still_gathering()
    {
        // given
        await using var harness = await _CreateHarnessAsync(maxSize: 100);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-1"), AbortToken);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-2"), AbortToken);

        // when
        await harness.ResetAsync(cancellationToken: AbortToken);

        // then: the buffered messages ran instead of holding the reset until its timeout, and the round is cleared
        _log.Batches.SelectMany(static batch => batch).Should().BeEquivalentTo(["o-1", "o-2"]);
        harness.Consumed.Should().BeEmpty();
        harness.Published.Should().BeEmpty();
        _clock.GetUtcNow().Should().Be(_Start);
    }

    [Fact]
    public async Task should_not_reset_while_a_running_consumer_holds_messages_it_has_not_stored()
    {
        // given: the consumer read o-1 and holds it before storing its received row, with o-2 handed over behind it,
        // while o-1's published row already reads Succeeded, so no storage row says either is still in flight
        var gate = new ReceiveGate();
        await using var harness = await _CreateHarnessAsync(maxSize: 100, gate: gate);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-1"), AbortToken);
        await gate.Entered.WaitAsync(AbortToken);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-2"), AbortToken);
        await harness.WaitForOutboxStatusAsync<BatchOrder>(
            StatusName.Succeeded,
            static order => string.Equals(order.Id, "o-2", StringComparison.Ordinal),
            cancellationToken: AbortToken
        );

        try
        {
            // when
            var reset = () => harness.ResetAsync(TimeSpan.FromMilliseconds(200), AbortToken);

            // then: it waits for both instead of dropping them, or clearing while they still run
            await reset
                .Should()
                .ThrowAsync<TimeoutException>()
                .WithMessage("*ResetAsync*transport message*no consumer has taken in*");
        }
        finally
        {
            gate.Release();
        }

        // and: the reset that gave up dropped o-2, which the consumer had not started, so once the consumer takes o-1
        // in, the next reset runs o-1 alone before it clears the round
        await harness.ResetAsync(cancellationToken: AbortToken);
        _log.Batches.SelectMany(static batch => batch).Should().Equal("o-1");
        harness.Consumed.Should().BeEmpty();
    }

    [Fact]
    public async Task should_drop_what_a_paused_consumer_holds_instead_of_waiting_on_it_in_a_reset()
    {
        // given: the consumer is paused, as an open circuit pauses it, and the transport handed o-1 to it
        var clients = new ConsumerClientRecorder();
        await using var harness = await _CreateHarnessAsync(maxSize: 100, clients: clients);
        await clients.PauseAllAsync(AbortToken);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-1"), AbortToken);
        await harness.WaitForOutboxStatusAsync<BatchOrder>(StatusName.Succeeded, cancellationToken: AbortToken);

        // when
        await harness.ResetAsync(cancellationToken: AbortToken);

        // then: the reset returned without o-1, and o-1 does not run once the consumer resumes; the consumer reads in
        // order, so o-1 would reach the batch ahead of o-2
        await clients.ResumeAllAsync(AbortToken);
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-2"), AbortToken);
        await harness.FlushBatchesAsync(cancellationToken: AbortToken);
        _log.Batches.SelectMany(static batch => batch).Should().Equal("o-2");
    }

    [Fact]
    public async Task should_drop_a_rejected_message_whose_redelivery_comes_due_while_a_reset_waits()
    {
        // given: the consumer handed o-1 back to the transport before storing it, so the transport waits out its
        // redelivery delay on the back-off clock, and o-2 holds the reset open in the receive stage
        var backoffClock = new TimerSignalingFakeTimeProvider(_Start);
        var receiver = new FirstDeliveryRejecter();
        await using var harness = await _CreateHarnessAsync(
            maxSize: 100,
            rejecter: receiver,
            backoffClock: backoffClock
        );
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-1"), AbortToken);
        // The first redelivery waits about a second; the host keeps longer timers of its own on the same clock.
        await backoffClock.WaitForTimerAsync(
            static due => due > TimeSpan.Zero && due <= TimeSpan.FromSeconds(1),
            AbortToken
        );
        await harness.Queue.EnqueueAsync(BatchOrder.Topic, new BatchOrder("o-2"), AbortToken);
        await receiver.Gate.Entered.WaitAsync(AbortToken);

        // when: o-1's delay ends while the reset waits for o-2
        var reset = harness.ResetAsync(cancellationToken: AbortToken);
        backoffClock.Advance(TimeSpan.FromMinutes(1));
        receiver.Gate.Release();
        await reset;

        // then: o-1 never reached the consumer again, so the reset neither ran it nor waited on it
        receiver.Deliveries.Should().HaveCount(2);
        _log.Batches.SelectMany(static batch => batch).Should().Equal("o-2");
    }

    [Fact]
    public async Task should_refuse_to_flush_when_the_host_replaced_the_dispatcher()
    {
        // given: a host whose own dispatcher, not the framework's, owns its batches
        await using var harness = await _CreateHarnessAsync(maxSize: 100, replaceDispatcher: true);

        // when
        var flush = () => harness.FlushBatchesAsync(cancellationToken: AbortToken);

        // then: it says why at once, instead of closing nothing and waiting out its timeout
        await flush.Should().ThrowAsync<InvalidOperationException>().WithMessage("*replaced IDispatcher*");
    }

    private Task<MessagingTestHarness> _CreateHarnessAsync(
        int maxSize,
        bool replaceDispatcher = false,
        ReceiveGate? gate = null,
        ConsumerClientRecorder? clients = null,
        FirstDeliveryRejecter? rejecter = null,
        TimeProvider? backoffClock = null
    )
    {
        return MessagingTestHarness.CreateAsync(
            services =>
            {
                if (replaceDispatcher)
                {
                    // Registered before AddHeadlessMessaging so it wins the framework's TryAdd.
                    services.AddSingleton<IDispatcher, IdleDispatcher>();
                }

                if (backoffClock is not null)
                {
                    // Registered before AddHeadlessMessaging so it wins the framework's TryAdd.
                    services.AddKeyedSingleton(MessagingOptions.BackoffClockServiceKey, backoffClock);
                }

                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton(_log);
                services.ConfigureMessaging(messaging =>
                {
                    messaging.Message(BatchOrder.Topic, MessageLanes.Queue);
                    messaging.AddModule<BatchOrderModule>();
                });
                var messaging = services.AddHeadlessMessaging(setup =>
                {
                    setup.UseInMemory();
                    setup.UseInMemoryStorage();
                    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
                    setup.Tune(BatchOrderProjection.Identity, consumer =>
                        consumer.Batch(maxSize, TimeSpan.FromSeconds(1))
                    );
                });

                if (gate is not null)
                {
                    services.AddSingleton(gate);
                    messaging.AddReceiveMiddleware<ReceiveGateMiddleware>();
                }

                if (rejecter is not null)
                {
                    services.AddSingleton(rejecter);
                    messaging.AddReceiveMiddleware<FirstDeliveryRejecterMiddleware>();
                }

                if (clients is not null)
                {
                    // The transport's factory stays the one that creates clients; the recorder only keeps them.
                    var transportFactory = services.Last(static descriptor =>
                        descriptor.ServiceType == typeof(IConsumerClientFactory) && !descriptor.IsKeyedService
                    );
                    var transportFactoryType = transportFactory.ImplementationType!;
                    services.Remove(transportFactory);
                    services.AddSingleton(transportFactoryType);
                    services.AddSingleton(clients);
                    services.AddSingleton<IConsumerClientFactory>(sp => new RecordingConsumerClientFactory(
                        (IConsumerClientFactory)sp.GetRequiredService(transportFactoryType),
                        sp.GetRequiredService<ConsumerClientRecorder>()
                    ));
                }
            },
            AbortToken
        );
    }
}

/// <summary>
/// Holds every delivery in the receive stage, after the transport handed it to the consumer and before its received row
/// is stored, until the test releases it.
/// </summary>
public sealed class ReceiveGate
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once a delivery reaches the gate.</summary>
    public Task Entered => _entered.Task;

    public void Release() => _released.TrySetResult();

    internal async ValueTask PassAsync()
    {
        _entered.TrySetResult();
        await _released.Task.ConfigureAwait(false);
    }
}

public sealed class ReceiveGateMiddleware(ReceiveGate gate) : IReceiveMiddleware
{
    public async ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
    {
        await gate.PassAsync().ConfigureAwait(false);
        await next(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Cancels the first delivery in the receive stage, before its received row is stored, which the core answers by
/// rejecting it to the transport for a later redelivery; holds every later delivery at <see cref="Gate"/>.
/// </summary>
public sealed class FirstDeliveryRejecter
{
    private readonly ConcurrentQueue<string> _deliveries = new();
    private int _received;

    /// <summary>The message id of every delivery that reached the receive stage, in order.</summary>
    public IReadOnlyList<string> Deliveries => [.. _deliveries];

    public ReceiveGate Gate { get; } = new();

    internal async ValueTask ReceiveAsync(string messageId, CancellationToken cancellationToken)
    {
        _deliveries.Enqueue(messageId);
        if (Interlocked.Increment(ref _received) == 1)
        {
            // Bound to the receive's own token, as a stopping host cancels it, so the core rejects the delivery to
            // the transport instead of storing it as poison.
            throw new OperationCanceledException(cancellationToken);
        }

        await Gate.PassAsync().ConfigureAwait(false);
    }
}

public sealed class FirstDeliveryRejecterMiddleware(FirstDeliveryRejecter rejecter) : IReceiveMiddleware
{
    public async ValueTask InvokeAsync(ReceiveContext context, ReceiveNext next, CancellationToken cancellationToken)
    {
        await rejecter.ReceiveAsync(context.MessageId, context.CancellationToken).ConfigureAwait(false);
        await next(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Keeps every consumer client the host creates, so a test can pause them as an open circuit does.</summary>
public sealed class ConsumerClientRecorder
{
    private readonly ConcurrentQueue<IConsumerClient> _clients = new();

    public async Task PauseAllAsync(CancellationToken cancellationToken)
    {
        _clients.Should().NotBeEmpty("the host creates its consumer clients when it starts");
        foreach (var client in _clients)
        {
            await client.PauseAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task ResumeAllAsync(CancellationToken cancellationToken)
    {
        foreach (var client in _clients)
        {
            await client.ResumeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal void Add(IConsumerClient client) => _clients.Enqueue(client);
}

public sealed class RecordingConsumerClientFactory(IConsumerClientFactory inner, ConsumerClientRecorder recorder)
    : IConsumerClientFactory
{
    public async Task<IConsumerClient> CreateAsync(
        ConsumerClientRequest request,
        CancellationToken cancellationToken = default
    )
    {
        var client = await inner.CreateAsync(request, cancellationToken).ConfigureAwait(false);
        recorder.Add(client);

        return client;
    }
}

/// <summary>A dispatcher a host put in place of the framework's; it never runs anything.</summary>
public sealed class IdleDispatcher : IDispatcher
{
    public ValueTask StartAsync(CancellationToken stoppingToken) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public ValueTask EnqueueToPublish(MediumMessage message, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public ValueTask EnqueueToExecute(
        MediumMessage message,
        ConsumerExecutorDescriptor? descriptor = null,
        CancellationToken cancellationToken = default
    ) => ValueTask.CompletedTask;

    public Task EnqueueToScheduler(
        MediumMessage message,
        DateTimeOffset publishTime,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    ) => Task.CompletedTask;
}
