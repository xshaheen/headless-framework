// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.InMemory;
using Headless.Messaging.Transport;
using Headless.Testing.Tests;
using Headless.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryConsumerClientTests : TestBase
{
    private readonly MemoryQueue _queue;
    private readonly InMemoryConsumerClient _client;

    public InMemoryConsumerClientTests()
    {
        var logger = Substitute.For<ILogger<MemoryQueue>>();
        _queue = new MemoryQueue(logger);
        _client = new InMemoryConsumerClient(_queue, "test-group", 1);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _client.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public void should_return_in_memory_broker_address()
    {
        // when
        var address = _client.BrokerAddress;

        // then
        address.Name.Should().Be("in_memory");
        address.Endpoint.Should().Be("localhost");
    }

    [Fact]
    public async Task should_subscribe_to_topics()
    {
        // given
        var messageNames = new[] { "messageName-1", "messageName-2", "messageName-3" };

        // when
        await _client.SubscribeAsync(messageNames, AbortToken);

        // then - should complete without exception
        _client.Should().NotBeNull();
    }

    [Fact]
    public async Task should_throw_when_subscribing_with_null_topics()
    {
        // when
        var action = async () => await _client.SubscribeAsync(null!);

        // then
        await action.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task should_invoke_callback_on_message_received()
    {
        // given
        await _client.SubscribeAsync(["test-messageName"], AbortToken);

        var received = new TaskCompletionSource<(TransportMessage Message, object? Sender)>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _client.OnMessageCallback = (msg, sender) =>
        {
            received.TrySetResult((msg, sender));
            return Task.CompletedTask;
        };

        var message = _CreateTestMessage("msg-1", "test-messageName");

        using var cts = new CancellationTokenSource();
        _StartListening(_client, cts.Token);

        // when
        _queue.SendBus(message);

        var (receivedMessage, receivedSender) = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();

        // then
        receivedMessage.Id.Should().Be("msg-1");
        receivedSender.Should().NotBeNull("the sender is the settlement token a reject requeues");
    }

    [Fact]
    public async Task should_not_block_the_calling_thread_while_waiting_for_a_message()
    {
        // given
        await _client.SubscribeAsync(["test-messageName"], AbortToken);
        using var cts = new CancellationTokenSource();

        // A blocking take would never return on its own, so a deadline keeps a regression a failure, not a hang. It
        // is long, because a blocking take returns only once it fires, already completed, which the check below
        // catches; a short deadline would let a stalled runner complete a non-blocking call too.
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        // when - the call runs on this thread until its first real await, so a blocking take would hold it here
        var listening = _client.ListeningAsync(TimeSpan.FromSeconds(5), cts.Token).AsTask();

        // then
        listening.IsCompleted.Should().BeFalse("the call must return to the caller while it waits for a message");

        await cts.CancelAsync();
        var act = async () => await listening.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_commit_and_release_semaphore()
    {
        // given
        await _client.SubscribeAsync(["test-messageName"], AbortToken);

        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnMessageCallback = async (_, sender) =>
        {
            await _client.CommitAsync(sender);
            committed.SetResult();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(_client, cts.Token);

        // when
        _queue.SendBus(_CreateTestMessage("msg-1", "test-messageName"));

        await committed.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();

        // then
        committed.Task.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task should_reject_and_release_semaphore()
    {
        // given
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "reject-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["reject-messageName"], AbortToken);

        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveries = 0;
        client.OnMessageCallback = async (_, sender) =>
        {
            if (Interlocked.Increment(ref deliveries) == 1)
            {
                await client.RejectAsync(sender, AbortToken);
                rejected.SetResult();
                return;
            }

            await client.CommitAsync(sender, AbortToken);
            committed.TrySetResult();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);

        // when
        _queue.SendBus(_CreateTestMessage("msg-1", "reject-messageName"));
        await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        clock.Advance(_MaxFirstRedeliveryDelay);

        // then: the rejected delivery comes back and settles; the slot it held was released, or it could not run
        await committed.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();
        deliveries.Should().Be(2);
    }

    [Fact]
    public async Task should_redeliver_a_rejected_message_to_the_same_client_after_the_redelivery_delay()
    {
        // given
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "redeliver-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["redeliver-messageName"], AbortToken);

        var deliveredIds = new ConcurrentQueue<string>();
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (message, sender) =>
        {
            deliveredIds.Enqueue(message.Id);
            if (deliveredIds.Count == 1)
            {
                await client.RejectAsync(sender, AbortToken);
                rejected.SetResult();
                return;
            }

            await client.CommitAsync(sender, AbortToken);
            redelivered.TrySetResult();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "redeliver-messageName"));
        await rejected.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // when
        clock.Advance(_MaxFirstRedeliveryDelay);

        // then
        await redelivered.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();
        deliveredIds.Should().Equal("msg-1", "msg-1");
    }

    [Fact]
    public async Task should_not_redeliver_a_rejected_message_before_the_first_redelivery_delay_elapses()
    {
        // given
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "early-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["early-messageName"], AbortToken);

        var deliveredIds = new ConcurrentQueue<string>();
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (message, sender) =>
        {
            deliveredIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                sentinelDelivered.TrySetResult();
            }
            else if (deliveredIds.Count == 1)
            {
                await client.RejectAsync(sender, AbortToken);
                rejected.SetResult();
            }
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "early-messageName"));
        await rejected.Task.Bounded();

        // when: just short of the shortest first delay (a second jittered down by at most a quarter)
        clock.Advance(_MinFirstRedeliveryDelay - TimeSpan.FromMilliseconds(1));

        // The redelivery is written into the client's FIFO channel when its delay ends, so an early one sits ahead of a
        // sentinel sent now; waiting for the sentinel gives it the time to show up.
        _queue.SendBus(_CreateTestMessage("sentinel", "early-messageName"));
        await sentinelDelivered.Task.Bounded();

        // then: an immediate requeue would spin on a delivery the core keeps rejecting
        await cts.CancelAsync();
        deliveredIds.Should().Equal("msg-1", "sentinel");
    }

    [Fact]
    public async Task should_release_at_once_and_redeliver_after_the_core_delay_when_rejected_with_a_longer_delay()
    {
        // given
        var coreDelay = TimeSpan.FromSeconds(20);
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "core-delay-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["core-delay-messageName"], AbortToken);

        var deliveredIds = new ConcurrentQueue<string>();
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (message, sender) =>
        {
            deliveredIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                sentinelDelivered.TrySetResult();
                return;
            }

            if (deliveredIds.Count == 1)
            {
                // The reject completes without the clock moving: the delivery is not held for the delay.
                await client.RejectAsync(sender, coreDelay, AbortToken);
                rejected.SetResult();
                return;
            }

            await client.CommitAsync(sender, AbortToken);
            redelivered.TrySetResult();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "core-delay-messageName"));
        await rejected.Task.Bounded();

        // when: past the transport's own first delay, but short of the core's
        clock.Advance(coreDelay - TimeSpan.FromMilliseconds(1));

        // A redelivery that ignored the core's delay would be in the FIFO channel ahead of a sentinel sent now.
        _queue.SendBus(_CreateTestMessage("sentinel", "core-delay-messageName"));
        await sentinelDelivered.Task.Bounded();
        var deliveredBeforeCoreDelay = deliveredIds.ToArray();
        clock.Advance(TimeSpan.FromMilliseconds(1));

        // then
        await redelivered.Task.Bounded();
        await cts.CancelAsync();
        deliveredBeforeCoreDelay.Should().Equal("msg-1", "sentinel");
        deliveredIds.Should().Equal("msg-1", "sentinel", "msg-1");
    }

    [Fact]
    public async Task should_wait_longer_before_each_further_redelivery_of_a_rejected_message()
    {
        // given: a message rejected on its first two deliveries
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "growth-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["growth-messageName"], AbortToken);

        var deliveries = 0;
        using var delivered = new SemaphoreSlim(0);
        var sentinelDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (message, sender) =>
        {
            if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                await client.CommitAsync(sender, AbortToken);
                sentinelDelivered.TrySetResult();
                return;
            }

            if (Interlocked.Increment(ref deliveries) <= 2)
            {
                await client.RejectAsync(sender, AbortToken);
            }
            else
            {
                await client.CommitAsync(sender, AbortToken);
            }

            delivered.Release();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "growth-messageName"));
        (await delivered.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();

        // when: the first delay (at most one second) passes
        clock.Advance(TimeSpan.FromSeconds(1) + TimeSpan.FromMilliseconds(1));
        (await delivered.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();

        // then: the second delay is at least 1.5 seconds, so a FIFO sentinel arrives ahead of any third redelivery
        clock.Advance(TimeSpan.FromMilliseconds(1400));
        _queue.SendBus(_CreateTestMessage("sentinel", "growth-messageName"));
        await sentinelDelivered.Task.Bounded();
        Volatile.Read(ref deliveries).Should().Be(2);

        clock.Advance(TimeSpan.FromMilliseconds(601));
        (await delivered.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();
        await cts.CancelAsync();
        deliveries.Should().Be(3);
    }

    [Fact]
    public async Task should_not_grow_concurrency_when_a_message_is_rejected_repeatedly()
    {
        // given
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "slots-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["slots-messageName"], AbortToken);

        await using var canary = new InMemoryConsumerClient(_queue, "slots-canary", 1);
        await canary.SubscribeAsync(["slots-messageName"], AbortToken);
        var canarySawSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        canary.OnMessageCallback = async (message, sender) =>
        {
            await canary.CommitAsync(sender, AbortToken);
            if (string.Equals(message.Id, "blocking-2", StringComparison.Ordinal))
            {
                canarySawSecond.TrySetResult();
            }
        };

        const int rejections = 3;
        var rejectCount = 0;
        using var rejectedOnce = new SemaphoreSlim(0);
        var rejectedDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        var maxRunning = 0;
        var blockingStarted = 0;
        var blockingCompleted = 0;
        var firstBlockingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allBlockingDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (message, sender) =>
        {
            if (string.Equals(message.Id, "rejected", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref rejectCount) <= rejections)
                {
                    await client.RejectAsync(sender, AbortToken);
                    rejectedOnce.Release();
                    return;
                }

                await client.CommitAsync(sender, AbortToken);
                rejectedDone.TrySetResult();
                return;
            }

            var now = Interlocked.Increment(ref running);
            Interlocked.Increment(ref blockingStarted);
            firstBlockingStarted.TrySetResult();
            int seen;
            while (now > (seen = Volatile.Read(ref maxRunning)))
            {
                Interlocked.CompareExchange(ref maxRunning, now, seen);
            }

            await blockingGate.Task.Bounded();
            Interlocked.Decrement(ref running);
            await client.CommitAsync(sender, AbortToken);
            if (Interlocked.Increment(ref blockingCompleted) == 2)
            {
                allBlockingDone.TrySetResult();
            }
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _StartListening(canary, cts.Token);
        _queue.SendBus(_CreateTestMessage("rejected", "slots-messageName"));
        for (var i = 0; i < rejections; i++)
        {
            (await rejectedOnce.WaitAsync(TimeSpan.FromSeconds(5), AbortToken)).Should().BeTrue();
            clock.Advance(ReconnectBackoff.Ceiling);
        }

        await rejectedDone.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // when: both messages hit the broker; the canary proves the second crossed dispatch while the first is held
        _queue.SendBus(_CreateTestMessage("blocking-1", "slots-messageName"));
        _queue.SendBus(_CreateTestMessage("blocking-2", "slots-messageName"));
        await firstBlockingStarted.Task.Bounded();
        await canarySawSecond.Task.Bounded();

        // then: one handler at a time, as configured, however many times a delivery was rejected
        Volatile.Read(ref blockingStarted).Should().Be(1);
        blockingGate.SetResult();
        await allBlockingDone.Task.Bounded();
        await cts.CancelAsync();
        Volatile.Read(ref maxRunning).Should().Be(1);
    }

    [Fact]
    public async Task should_drop_a_rejected_message_when_the_client_stops_before_the_redelivery_delay_ends()
    {
        // given
        var clock = new FakeTimeProvider();
        var client = new InMemoryConsumerClient(_queue, "stopped-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["stopped-messageName"], AbortToken);

        var deliveries = 0;
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (_, sender) =>
        {
            Interlocked.Increment(ref deliveries);
            await client.RejectAsync(sender, AbortToken);
            rejected.TrySetResult();
        };

        using var cts = new CancellationTokenSource();
        var listening = _ListenAsync(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "stopped-messageName"));
        await rejected.Task.Bounded();

        // when
        await client.DisposeAsync();
        clock.Advance(ReconnectBackoff.Ceiling);

        // then: disposal ends the listening loop, so once it has returned nothing can deliver the message again
        await listening.Bounded();
        await cts.CancelAsync();
        deliveries.Should().Be(1);
    }

    [Fact]
    public async Task should_drop_a_rejected_message_when_pending_messages_are_drained_before_the_redelivery_delay_ends()
    {
        // given
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "drained-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["drained-messageName"], AbortToken);

        var deliveredIds = new ConcurrentQueue<string>();
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (message, sender) =>
        {
            deliveredIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                sentinelDelivered.TrySetResult();
                return;
            }

            await client.RejectAsync(sender, AbortToken);
            rejected.TrySetResult();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "drained-messageName"));
        await rejected.Task.Bounded();

        // when
        client.DrainPendingMessages();
        clock.Advance(ReconnectBackoff.Ceiling);

        // then: a redelivery the drain failed to discard sits in the FIFO channel ahead of a sentinel sent now
        _queue.SendBus(_CreateTestMessage("sentinel", "drained-messageName"));
        await sentinelDelivered.Task.Bounded();
        await cts.CancelAsync();
        deliveredIds
            .Should()
            .Equal(
                ["msg-1", "sentinel"],
                "a drain discards pending work, including a redelivery still waiting on its delay"
            );
    }

    [Fact]
    public async Task should_drop_only_the_redelivery_still_waiting_on_its_delay_when_dropping_pending_redeliveries()
    {
        // given: msg-1 was rejected and waits out its redelivery delay, while msg-2 is queued for the paused client
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "redeliveries-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["redeliveries-messageName"], AbortToken);

        var deliveredIds = new ConcurrentQueue<string>();
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (message, sender) =>
        {
            deliveredIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "msg-1", StringComparison.Ordinal))
            {
                await client.RejectAsync(sender, AbortToken);
                rejected.TrySetResult();
                return;
            }

            await client.CommitAsync(sender, AbortToken);
            if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                sentinelDelivered.TrySetResult();
            }
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "redeliveries-messageName"));
        await rejected.Task.Bounded();
        await client.PauseAsync(AbortToken);
        _queue.SendBus(_CreateTestMessage("msg-2", "redeliveries-messageName"));

        // when
        _queue.DropPendingRedeliveries();
        clock.Advance(ReconnectBackoff.Ceiling);

        // then: msg-2 still runs once the client resumes, and msg-1 does not come back ahead of a sentinel sent now
        await client.ResumeAsync(AbortToken);
        _queue.SendBus(_CreateTestMessage("sentinel", "redeliveries-messageName"));
        await sentinelDelivered.Task.Bounded();
        await cts.CancelAsync();
        deliveredIds.Should().Equal("msg-1", "msg-2", "sentinel");
    }

    [Fact]
    public async Task should_not_throw_or_redeliver_when_rejecting_after_the_client_stopped()
    {
        // given
        var clock = new FakeTimeProvider();
        var client = new InMemoryConsumerClient(_queue, "late-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["late-messageName"], AbortToken);

        var deliveries = 0;
        var delivered = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (_, sender) =>
        {
            Interlocked.Increment(ref deliveries);
            delivered.TrySetResult(sender);
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        var listening = _ListenAsync(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "late-messageName"));
        var sender = await delivered.Task.Bounded();
        await client.DisposeAsync();

        // when
        var act = async () => await client.RejectAsync(sender, AbortToken);

        // then
        await act.Should().NotThrowAsync();
        clock.Advance(ReconnectBackoff.Ceiling);

        // disposal ends the listening loop, so once it has returned nothing can deliver the message again
        await listening.Bounded();
        await cts.CancelAsync();
        deliveries.Should().Be(1);
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    public async Task should_redeliver_a_delivery_whose_callback_throws_and_keep_consuming(byte concurrency)
    {
        // given
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "throw-group", concurrency, redeliveryClock: clock);
        await client.SubscribeAsync(["throw-messageName"], AbortToken);

        var deliveredIds = new ConcurrentQueue<string>();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        client.OnLogCallback = args =>
        {
            if (args.LogType == MqLogType.ExceptionReceived)
            {
                faulted.TrySetResult();
            }
        };
        client.OnMessageCallback = async (message, sender) =>
        {
            deliveredIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "next", StringComparison.Ordinal))
            {
                await client.CommitAsync(sender, AbortToken);
                nextDelivered.TrySetResult();
                return;
            }

            if (Interlocked.Increment(ref attempts) == 1)
            {
                throw new InvalidOperationException("callback failure");
            }

            await client.CommitAsync(sender, AbortToken);
            redelivered.TrySetResult();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "throw-messageName"));
        await faulted.Task.Bounded();

        // when: the listener takes the next message while the failed one waits out its back-off
        _queue.SendBus(_CreateTestMessage("next", "throw-messageName"));
        await nextDelivered.Task.Bounded();
        clock.Advance(_MaxFirstRedeliveryDelay);

        // then
        await redelivered.Task.Bounded();
        await cts.CancelAsync();
        deliveredIds.Should().Equal("msg-1", "next", "msg-1");
    }

    [Theory]
    [InlineData(false, (byte)0)]
    [InlineData(false, (byte)1)]
    [InlineData(true, (byte)0)]
    [InlineData(true, (byte)1)]
    public async Task should_not_redeliver_again_a_delivery_the_callback_settled_before_it_threw(
        bool rejectBeforeThrowing,
        byte concurrency
    )
    {
        // given
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(
            _queue,
            "settled-group",
            concurrency,
            redeliveryClock: clock
        );
        await client.SubscribeAsync(["settled-messageName"], AbortToken);

        var deliveredIds = new ConcurrentQueue<string>();
        var faulted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        client.OnLogCallback = args =>
        {
            if (args.LogType == MqLogType.ExceptionReceived)
            {
                faulted.TrySetResult();
            }
        };
        client.OnMessageCallback = async (message, sender) =>
        {
            deliveredIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                sentinelDelivered.TrySetResult();
                return;
            }

            if (Interlocked.Increment(ref attempts) > 1)
            {
                await client.CommitAsync(sender, AbortToken);
                redelivered.TrySetResult();
                return;
            }

            if (rejectBeforeThrowing)
            {
                await client.RejectAsync(sender, AbortToken);
            }
            else
            {
                await client.CommitAsync(sender, AbortToken);
            }

            throw new InvalidOperationException("callback failure after settling");
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "settled-messageName"));
        await faulted.Task.Bounded();

        // when: every back-off a second requeue could wait has elapsed
        clock.Advance(ReconnectBackoff.Ceiling);
        if (rejectBeforeThrowing)
        {
            await redelivered.Task.Bounded();
        }

        // The redeliveries are written into the client's FIFO channel when their delay ends, so a second one would sit
        // ahead of a sentinel sent now.
        _queue.SendBus(_CreateTestMessage("sentinel", "settled-messageName"));
        await sentinelDelivered.Task.Bounded();

        // then: the reject requeues the delivery once, and the throw that follows a settlement requeues nothing
        await cts.CancelAsync();
        if (rejectBeforeThrowing)
        {
            deliveredIds.Should().Equal("msg-1", "msg-1", "sentinel");
        }
        else
        {
            deliveredIds.Should().Equal("msg-1", "sentinel");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task should_wait_for_a_running_handler_before_disposing(byte concurrency)
    {
        // given a handler still running when the client is disposed, on the listening loop or beside it
        var client = new InMemoryConsumerClient(_queue, "drain-group", concurrency);
        await client.SubscribeAsync(["drain-messageName"], AbortToken);

        var logs = new ConcurrentQueue<LogMessageEventArgs>();
        client.OnLogCallback = logs.Enqueue;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (_, _) =>
        {
            started.TrySetResult();
            await release.Task.Bounded();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "drain-messageName"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // when
        var disposing = client.DisposeAsync().AsTask();
        var completedBeforeHandler = disposing.IsCompleted;
        release.SetResult();
        await disposing.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();

        // then the handler finished and released its slot before the semaphore went away
        completedBeforeHandler.Should().BeFalse("disposal must wait for the running handler");
        logs.Should().NotContain(x => x.LogType == MqLogType.ExceptionReceived);
    }

    [Fact]
    public async Task should_wait_for_a_handler_started_but_not_yet_tracked_before_disposing()
    {
        // given a concurrent handler that runs while the listening loop has not reached the call that tracks it
        var client = new InMemoryConsumerClient(_queue, "untracked-group", 2, redeliveryClock: new FakeTimeProvider());
        await client.SubscribeAsync(["untracked-messageName"], AbortToken);

        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (_, _) =>
        {
            handlerStarted.TrySetResult();
            await releaseHandler.Task.Bounded();
        };
        var loopHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.HandlerStartedHookForTest = () =>
        {
            loopHeld.TrySetResult();
            return releaseLoop.Task.Bounded();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "untracked-messageName"));
        await Task.WhenAll(handlerStarted.Task, loopHeld.Task).Bounded();

        // when the client is disposed inside that gap
        var disposing = client.DisposeAsync().AsTask();
        var completedInsideTheGap = disposing.IsCompleted;
        releaseLoop.SetResult();
        releaseHandler.SetResult();
        await disposing.Bounded();
        await cts.CancelAsync();

        // then
        completedInsideTheGap.Should().BeFalse("disposal must wait for a handler that is running but not yet tracked");
    }

    [Fact]
    public async Task should_keep_the_handler_outcome_when_it_outlives_the_shutdown_drain()
    {
        // given a concurrent handler that finishes, with a fault of its own, only after the drain gave up on it
        await using var client = new InMemoryConsumerClient(_queue, "outlive-group", 2);
        await client.SubscribeAsync(["outlive-messageName"], AbortToken);

        var handlerFault = new InvalidOperationException("handler failed");
        var faults = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnLogCallback = log =>
        {
            if (log.Reason?.Contains("concurrent message handler", StringComparison.Ordinal) == true)
            {
                faults.TrySetResult(log.Reason);
            }
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = async (_, _) =>
        {
            started.TrySetResult();
            await release.Task.Bounded();
            throw handlerFault;
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        _queue.SendBus(_CreateTestMessage("msg-1", "outlive-messageName"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // when
        await ((IConsumerClient)client).ShutdownAsync(TimeSpan.Zero, AbortToken);
        release.SetResult();
        var reported = await faults.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();

        // then releasing the disposed semaphore does not replace the handler's own fault
        reported.Should().Contain(handlerFault.Message).And.NotContain(nameof(ObjectDisposedException));
    }

    [Fact]
    public async Task should_stop_listening_on_cancellation()
    {
        // given
        await _client.SubscribeAsync(["test-messageName"], AbortToken);

        using var cts = new CancellationTokenSource();
        var listenerStopped = false;
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnMessageCallback = (_, _) =>
        {
            listening.TrySetResult();
            return Task.CompletedTask;
        };

        var listenTask = Task.Run(
            async () =>
            {
                try
                {
                    await _client.ListeningAsync(TimeSpan.FromSeconds(30), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    listenerStopped = true;
                }
            },
            AbortToken
        );

        // when: a delivery proves the loop is running before it is cancelled, and awaiting the listener task itself
        // (bounded) instead of a fixed post-cancel delay keeps the assertion deterministic under CI scheduling pressure
        _queue.SendBus(_CreateTestMessage("msg-1", "test-messageName"));
        await listening.Task.Bounded();
        await cts.CancelAsync();
        await listenTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        listenerStopped.Should().BeTrue();
    }

    [Fact]
    public async Task should_unsubscribe_from_queue_on_dispose()
    {
        // given
        var logger = Substitute.For<ILogger<MemoryQueue>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var queue = new MemoryQueue(logger);
        var client = new InMemoryConsumerClient(queue, "dispose-group", 1);
        await client.SubscribeAsync(["dispose-messageName"], AbortToken);

        // when
        await client.DisposeAsync();

        // then - disposed client removes the binding; send is a silent no-op (real-broker semantics). A disposed
        // client's channel is closed either way, so the queue reporting that nobody subscribes is what shows the
        // binding went (event 3008, NoSubscribersBus); a binding left behind would be delivered to a closed channel.
        var act = () => queue.SendBus(_CreateTestMessage("msg-1", "dispose-messageName"));
        act.Should().NotThrow();
        logger
            .ReceivedCalls()
            .Should()
            .Contain(call =>
                string.Equals(call.GetMethodInfo().Name, nameof(ILogger.Log), StringComparison.Ordinal)
                && call.GetArguments()[1] is EventId
                && ((EventId)call.GetArguments()[1]!).Id == 3008
            );
    }

    [Fact]
    public async Task should_support_concurrent_message_processing()
    {
        // given
        var logger = Substitute.For<ILogger<MemoryQueue>>();
        var queue = new MemoryQueue(logger);
        const byte concurrency = 4;
        var client = new InMemoryConsumerClient(queue, "concurrent-group", concurrency);
        await client.SubscribeAsync(["concurrent-messageName"], AbortToken);

        var processedCount = 0;
        var maxConcurrent = 0;
        var currentConcurrent = 0;
        var lockObj = new Lock();
        const int messageCount = 10;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limitInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Handlers hold here, so the in-flight count can reach the concurrency limit no matter how fast each runs.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        client.OnMessageCallback = async (_, sender) =>
        {
            lock (lockObj)
            {
                currentConcurrent++;
                if (currentConcurrent > maxConcurrent)
                {
                    maxConcurrent = currentConcurrent;
                }

                if (currentConcurrent >= concurrency)
                {
                    limitInFlight.TrySetResult();
                }
            }

            await release.Task.Bounded();

            lock (lockObj)
            {
                currentConcurrent--;
                processedCount++;
                if (processedCount >= messageCount)
                {
                    tcs.TrySetResult();
                }
            }

            await client.CommitAsync(sender);
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);

        // when - send multiple messages
        for (var i = 0; i < messageCount; i++)
        {
            queue.SendBus(_CreateTestMessage($"msg-{i}", "concurrent-messageName"));
        }

        // Wait until the limit is in flight, then let every handler finish
        await limitInFlight.Task.Bounded();

        release.SetResult();
        await tcs.Task.Bounded();
        await cts.CancelAsync();
        await client.DisposeAsync();

        // then
        processedCount.Should().Be(messageCount);
        maxConcurrent.Should().Be(concurrency, "the client runs up to its concurrency limit at once, and no more");
    }

    [Fact]
    public async Task should_process_sequentially_when_concurrency_is_zero()
    {
        // given
        var logger = Substitute.For<ILogger<MemoryQueue>>();
        var queue = new MemoryQueue(logger);
        var client = new InMemoryConsumerClient(queue, "sequential-group", 0);
        await client.SubscribeAsync(["sequential-messageName"], AbortToken);

        var processOrder = new List<string>();
        var allProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.OnMessageCallback = (msg, _) =>
        {
            processOrder.Add(msg.Id);
            if (processOrder.Count == 3)
            {
                allProcessed.TrySetResult();
            }

            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);

        // when - send messages in order
        queue.SendBus(_CreateTestMessage("1", "sequential-messageName"));
        queue.SendBus(_CreateTestMessage("2", "sequential-messageName"));
        queue.SendBus(_CreateTestMessage("3", "sequential-messageName"));

        await allProcessed.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();
        await client.DisposeAsync();

        // then - should maintain order
        processOrder.Should().Equal(["1", "2", "3"]);
    }

    [Fact]
    public void should_set_and_get_log_callback()
    {
        // given
        // ReSharper disable once NotAccessedVariable
        LogMessageEventArgs? logArgs = null;
        Action<LogMessageEventArgs> callback = args => logArgs = args;

        // when
        _client.OnLogCallback = callback;

        // then
        _client.OnLogCallback.Should().Be(callback);
    }

    [Fact]
    public async Task should_not_stamp_consumer_identity_on_delivered_message()
    {
        // given
        await _client.SubscribeAsync(["test-messageName"], AbortToken);

        var received = new TaskCompletionSource<TransportMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnMessageCallback = (msg, _) =>
        {
            received.TrySetResult(msg);
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        _StartListening(_client, cts.Token);

        // when
        _queue.SendBus(_CreateTestMessage("msg-1", "test-messageName"));

        var receivedMessage = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();

        // then
        // The messaging core stamps the identity once the delivery is routed to a consumer.
        receivedMessage.GetConsumerIdentity().Should().BeNull();
    }

    // -------------------------------------------------------------------------
    // PauseAsync / ResumeAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task pause_and_resume_are_idempotent_when_repeated_or_not_paused()
    {
        // when — resuming before pausing, pausing twice, and resuming all succeed without throwing
        await _client.ResumeAsync(AbortToken);
        await _client.PauseAsync(AbortToken);
        await _client.PauseAsync(AbortToken);
        await _client.ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task pause_async_blocks_message_delivery()
    {
        // given
        await _client.SubscribeAsync(["test-messageName"], AbortToken);

        await using var canary = new InMemoryConsumerClient(_queue, "pause-canary", 1);
        await canary.SubscribeAsync(["test-messageName"], AbortToken);
        var canaryReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        canary.OnMessageCallback = async (_, sender) =>
        {
            await canary.CommitAsync(sender, AbortToken);
            canaryReceived.TrySetResult();
        };

        var receivedCount = 0;
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnMessageCallback = (_, _) =>
        {
            Interlocked.Increment(ref receivedCount);
            received.TrySetResult();
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        _StartListening(_client, cts.Token);
        _StartListening(canary, cts.Token);

        // when — pause then send; an unpaused canary on the same topic proves dispatch ran while the client stayed paused
        await _client.PauseAsync(AbortToken);
        _queue.SendBus(_CreateTestMessage("paused-msg", "test-messageName"));
        await canaryReceived.Task.Bounded();

        // then — message not delivered while paused
        Volatile.Read(ref receivedCount).Should().Be(0);

        // cleanup — resume, then wait for the resumed delivery deterministically
        await _client.ResumeAsync(AbortToken);
        await received.Task.Bounded();
        await cts.CancelAsync();

        // message should now have been delivered after resume
        Volatile.Read(ref receivedCount).Should().Be(1);
    }

    // -------------------------------------------------------------------------
    // DrainPendingMessages
    // -------------------------------------------------------------------------

    [Fact]
    public async Task should_drain_pending_messages_without_processing()
    {
        // given
        await _client.SubscribeAsync(["test-messageName"], AbortToken);

        _queue.SendBus(_CreateTestMessage("drain-1", "test-messageName"));
        _queue.SendBus(_CreateTestMessage("drain-2", "test-messageName"));

        // when — drain before any listener picks them up
        _client.DrainPendingMessages();

        // then — start listening; only a sentinel sent after the drain should arrive. The client's channel is FIFO, so a
        // message the drain left behind would reach the listener ahead of it.
        var receivedIds = new ConcurrentQueue<string>();
        var sentinelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnMessageCallback = (msg, _) =>
        {
            receivedIds.Enqueue(msg.Id);
            if (string.Equals(msg.Id, "sentinel", StringComparison.Ordinal))
            {
                sentinelReceived.TrySetResult();
            }

            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        _StartListening(_client, cts.Token);

        _queue.SendBus(_CreateTestMessage("sentinel", "test-messageName"));
        await sentinelReceived.Task.Bounded();
        await cts.CancelAsync();

        receivedIds.Should().Equal("sentinel");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_throw_when_draining_empty_or_disposed_client(bool disposeFirst)
    {
        // given
        var logger = Substitute.For<ILogger<MemoryQueue>>();
        var queue = new MemoryQueue(logger);
        await using var client = new InMemoryConsumerClient(queue, "drain-edge-group", 1);
        if (disposeFirst)
        {
            await client.DisposeAsync();
        }

        // when & then
        var act = client.DrainPendingMessages;
        act.Should().NotThrow();
    }

    [Fact]
    public async Task should_drop_the_delivery_a_paused_client_holds_at_its_pause_gate_when_drained()
    {
        // given: a paused client whose listening loop read msg-1 and waits at the pause gate, msg-2 queued behind it.
        // ListeningAsync runs on this thread until its first pending await, so it returns parked at the gate.
        await _client.SubscribeAsync(["paused-drain-messageName"], AbortToken);
        var receivedIds = new ConcurrentQueue<string>();
        var sentinelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnMessageCallback = (message, _) =>
        {
            receivedIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                sentinelReceived.TrySetResult();
            }

            return Task.CompletedTask;
        };

        await _client.PauseAsync(AbortToken);
        _queue.SendBus(_CreateTestMessage("msg-1", "paused-drain-messageName"));
        _queue.SendBus(_CreateTestMessage("msg-2", "paused-drain-messageName"));
        using var cts = new CancellationTokenSource();
        var listening = _client.ListeningAsync(TimeSpan.FromSeconds(5), cts.Token);

        // when
        _client.DrainPendingMessages();

        // then: neither is in flight, and neither runs once the client resumes
        _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 2, Outstanding: 0));
        await _client.ResumeAsync(AbortToken);
        _queue.SendBus(_CreateTestMessage("sentinel", "paused-drain-messageName"));
        await sentinelReceived.Task.Bounded();
        receivedIds.Should().Equal("sentinel");

        await cts.CancelAsync();
        await FluentActions.Awaiting(async () => await listening).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_drop_the_delivery_waiting_for_a_slot_behind_a_running_handler_when_drained()
    {
        // given: msg-1 holds the client's only slot, and the listening loop read msg-2 and waits for that slot.
        // ListeningAsync runs on this thread until its first pending await, the slot wait for msg-2, so it returns
        // with msg-2 parked there.
        await _client.SubscribeAsync(["slot-drain-messageName"], AbortToken);
        var receivedIds = new ConcurrentQueue<string>();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnMessageCallback = async (message, _) =>
        {
            receivedIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "msg-1", StringComparison.Ordinal))
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task;
            }
            else if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                sentinelReceived.TrySetResult();
            }
        };

        _queue.SendBus(_CreateTestMessage("msg-1", "slot-drain-messageName"));
        _queue.SendBus(_CreateTestMessage("msg-2", "slot-drain-messageName"));
        using var cts = new CancellationTokenSource();
        var listening = _client.ListeningAsync(TimeSpan.FromSeconds(5), cts.Token);
        await firstStarted.Task.Bounded();

        try
        {
            // when
            _client.DrainPendingMessages();

            // then: only the running msg-1 is still in flight
            _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 2, Outstanding: 1));
        }
        finally
        {
            // A failed assertion must not leave msg-1 holding the slot, or disposal waits out its shutdown drain.
            releaseFirst.TrySetResult();
        }

        // and: msg-2 never runs once the slot frees
        _queue.SendBus(_CreateTestMessage("sentinel", "slot-drain-messageName"));
        await sentinelReceived.Task.Bounded();
        receivedIds.Should().Equal("msg-1", "sentinel");

        await cts.CancelAsync();
        await FluentActions.Awaiting(async () => await listening).Should().ThrowAsync<OperationCanceledException>();
    }

    // --- Deliveries no consumer has taken in -------------------------------------------------------------

    [Fact]
    public async Task should_count_a_delivery_outstanding_until_its_consumer_settles_it()
    {
        // given
        await _client.SubscribeAsync(["counted-messageName"], AbortToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.OnMessageCallback = async (_, sender) =>
        {
            entered.SetResult();
            await settle.Task;
            await _client.CommitAsync(sender);
            settled.SetResult();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(_client, cts.Token);

        // when: the consumer read the delivery but has not settled it
        _queue.SendBus(_CreateTestMessage("msg-1", "counted-messageName"));
        await entered.Task.Bounded();

        // then
        _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 1, Outstanding: 1));

        settle.SetResult();
        await settled.Task.Bounded();
        _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 1, Outstanding: 0));
        await cts.CancelAsync();
    }

    [Fact]
    public async Task should_stop_counting_a_delivery_no_consumer_read_once_pending_messages_are_drained()
    {
        // given: nothing listens, so the delivery waits in the client
        await _client.SubscribeAsync(["drained-count-messageName"], AbortToken);
        _queue.SendBus(_CreateTestMessage("msg-1", "drained-count-messageName"));
        _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 1, Outstanding: 1));

        // when
        _client.DrainPendingMessages();

        // then
        _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 1, Outstanding: 0));
    }

    [Fact]
    public async Task should_stop_counting_a_delivery_no_consumer_read_once_the_client_stops()
    {
        // given
        var client = new InMemoryConsumerClient(_queue, "stopped-count-group", 1);
        await client.SubscribeAsync(["stopped-count-messageName"], AbortToken);
        _queue.SendBus(_CreateTestMessage("msg-1", "stopped-count-messageName"));

        // when
        await client.DisposeAsync();

        // then
        _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 1, Outstanding: 0));
    }

    [Fact]
    public async Task should_not_count_a_delivery_a_stopped_client_refused()
    {
        // given
        var client = new InMemoryConsumerClient(_queue, "refused-count-group", 1);
        await client.DisposeAsync();

        // when
        client.AddSubscribeMessage(_CreateTestMessage("msg-1", "refused-count-messageName"));

        // then
        _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 0, Outstanding: 0));
    }

    [Fact]
    public async Task should_stop_counting_a_delivery_whose_callback_was_cancelled_with_the_listening_loop()
    {
        // given: a serial client, whose loop stops when its callback ends in the loop's own cancellation
        await using var client = new InMemoryConsumerClient(_queue, "cancelled-count-group", 0);
        await client.SubscribeAsync(["cancelled-count-messageName"], AbortToken);
        using var cts = new CancellationTokenSource();
        client.OnMessageCallback = async (_, _) =>
        {
            await cts.CancelAsync();
            cts.Token.ThrowIfCancellationRequested();
        };

        var listening = _ListenAsync(client, cts.Token);

        // when
        _queue.SendBus(_CreateTestMessage("msg-1", "cancelled-count-messageName"));
        await listening.Bounded();

        // then
        _queue.ReadDeliveryCounts().Should().Be(new InMemoryDeliveryCounts(HandedOver: 1, Outstanding: 0));
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    public async Task should_stop_counting_a_delivery_whose_callback_returns_without_settling_it(byte concurrency)
    {
        // given
        await using var client = new InMemoryConsumerClient(_queue, "unsettled-group", concurrency);
        await client.SubscribeAsync(["unsettled-messageName"], AbortToken);
        var outstandingSeenBySentinel = new TaskCompletionSource<long>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        client.OnMessageCallback = (message, _) =>
        {
            // One delivery at a time, so the sentinel starts only after the first callback has ended. The handed-over
            // count is no use here: a send counts its delivery after writing it, so the callback can run first.
            if (string.Equals(message.Id, "sentinel", StringComparison.Ordinal))
            {
                outstandingSeenBySentinel.SetResult(_queue.ReadDeliveryCounts().Outstanding);
            }

            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);

        // when
        _queue.SendBus(_CreateTestMessage("msg-1", "unsettled-messageName"));
        _queue.SendBus(_CreateTestMessage("sentinel", "unsettled-messageName"));

        // then: only the sentinel itself is still outstanding
        (await outstandingSeenBySentinel.Task.Bounded()).Should().Be(1);
        _queue.ReadDeliveryCounts().HandedOver.Should().Be(2);
        await cts.CancelAsync();
    }

    [Fact]
    public async Task should_drop_paused_delivery_without_invoking_callback_on_shutdown()
    {
        var client = new InMemoryConsumerClient(_queue, "paused-shutdown-group", 1);
        await client.SubscribeAsync(["paused-shutdown-messageName"], AbortToken);
        await client.PauseAsync(AbortToken);

        var callbackCount = 0;
        client.OnMessageCallback = (_, _) =>
        {
            Interlocked.Increment(ref callbackCount);
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        var listening = _ListenAsync(client, cts.Token);
        await client.WaitUntilReadyAsync(AbortToken);

        _queue.SendBus(_CreateTestMessage("msg-paused", "paused-shutdown-messageName"));
        await _WaitForDeliveryAwaitingStartAsync(client);

        // Shutdown before cancelling the listening token must drop the parked delivery instead of invoking callback.
        await client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();
        await listening.Bounded();

        Volatile.Read(ref callbackCount).Should().Be(0);
        _queue.ReadDeliveryCounts().Outstanding.Should().Be(0);
    }

    [Fact]
    public async Task should_drop_slot_waiting_delivery_without_invoking_callback_on_shutdown()
    {
        var client = new InMemoryConsumerClient(_queue, "slot-shutdown-group", 1);
        await client.SubscribeAsync(["slot-shutdown-messageName"], AbortToken);

        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveredIds = new ConcurrentQueue<string>();

        client.OnMessageCallback = async (message, sender) =>
        {
            deliveredIds.Enqueue(message.Id);
            if (string.Equals(message.Id, "msg-1", StringComparison.Ordinal))
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.ConfigureAwait(false);
            }

            await client.CommitAsync(sender, AbortToken).ConfigureAwait(false);
        };

        using var cts = new CancellationTokenSource();
        var listening = _ListenAsync(client, cts.Token);
        await client.WaitUntilReadyAsync(AbortToken);

        _queue.SendBus(_CreateTestMessage("msg-1", "slot-shutdown-messageName"));
        await firstEntered.Task.Bounded();

        _queue.SendBus(_CreateTestMessage("msg-2", "slot-shutdown-messageName"));
        await _WaitForDeliveryAwaitingStartAsync(client);

        // Start shutdown while msg-1 holds the only slot and msg-2 is parked waiting for it.
        var shutdownTask = client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        releaseFirst.TrySetResult();
        await shutdownTask.Bounded();
        await cts.CancelAsync();
        await listening.Bounded();

        deliveredIds.Should().Equal("msg-1");
        _queue.ReadDeliveryCounts().Outstanding.Should().Be(0);
    }

    [Fact]
    public async Task should_clamp_redelivery_delay_above_task_delay_limit_instead_of_dropping_message()
    {
        var clock = new FakeTimeProvider();
        await using var client = new InMemoryConsumerClient(_queue, "max-delay-group", 1, redeliveryClock: clock);
        await client.SubscribeAsync(["max-delay-messageName"], AbortToken);

        var deliveries = 0;
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var redelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        client.OnMessageCallback = async (_, sender) =>
        {
            if (Interlocked.Increment(ref deliveries) == 1)
            {
                await client.RejectAsync(sender, TimeSpan.MaxValue, AbortToken);
                rejected.TrySetResult();
                return;
            }

            await client.CommitAsync(sender, AbortToken);
            redelivered.TrySetResult();
        };

        using var cts = new CancellationTokenSource();
        _StartListening(client, cts.Token);
        await client.WaitUntilReadyAsync(AbortToken);

        _queue.SendBus(_CreateTestMessage("msg-max", "max-delay-messageName"));
        await rejected.Task.Bounded();

        clock.Advance(TimeSpan.FromMilliseconds(uint.MaxValue - 1));

        await redelivered.Task.Bounded(TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        Volatile.Read(ref deliveries).Should().Be(2);
    }

    private static async Task _WaitForDeliveryAwaitingStartAsync(InMemoryConsumerClient client)
    {
        var field = typeof(InMemoryConsumerClient).GetField(
            "_deliveryAwaitingStart",
            System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.DeclaredOnly
        )!;

        for (var i = 0; i < 10_000; i++)
        {
            if (field.GetValue(client) is not null)
            {
                return;
            }

            await Task.Yield();
        }

        throw new TimeoutException("Expected delivery to park in _deliveryAwaitingStart.");
    }

    // The first redelivery waits about a second, jittered down by at most a quarter.
    private static readonly TimeSpan _MinFirstRedeliveryDelay = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan _MaxFirstRedeliveryDelay = TimeSpan.FromSeconds(1);

    private void _StartListening(InMemoryConsumerClient client, CancellationToken cancellationToken)
    {
        _ = _ListenAsync(client, cancellationToken);
    }

    private Task _ListenAsync(InMemoryConsumerClient client, CancellationToken cancellationToken)
    {
        return Task.Run(
            async () =>
            {
                try
                {
                    await client.ListeningAsync(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (OperationCanceledException) { }
            },
            AbortToken
        );
    }

    private static TransportMessage _CreateTestMessage(string id, string messageName)
    {
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = id,
            [Headers.MessageName] = messageName,
        };

        return new TransportMessage(headers, ReadOnlyMemory<byte>.Empty);
    }
}
