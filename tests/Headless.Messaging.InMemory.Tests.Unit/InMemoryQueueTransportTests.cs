// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Messaging.InMemory;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class InMemoryQueueTransportTests : TestBase
{
    private readonly InMemoryQueueTransport _transport;
    private readonly InMemoryConsumerClient _consumerClient;

    public InMemoryQueueTransportTests()
    {
        var queueLogger = Substitute.For<ILogger<MemoryQueue>>();
        var transportLogger = Substitute.For<ILogger<InMemoryQueueTransport>>();

        var queue = new MemoryQueue(queueLogger);
        _transport = new InMemoryQueueTransport(queue, transportLogger);
        _consumerClient = new InMemoryConsumerClient(queue, "test-group", 1, MessageLane.Queue);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _consumerClient.DisposeAsync();
        await _transport.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_return_failed_result_without_sending_when_sending_after_dispose()
    {
        var transport = new InMemoryQueueTransport(
            new MemoryQueue(Substitute.For<ILogger<MemoryQueue>>()),
            Substitute.For<ILogger<InMemoryQueueTransport>>()
        );
        await transport.DisposeAsync();

        var result = await transport.SendAsync(_CreateTestMessage("msg-1", "jobs"), AbortToken);

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_return_the_cause_in_a_message_send_failure_when_the_queue_throws()
    {
        var cause = new InvalidOperationException("The queue is broken.");

        var result = await InMemoryTransportCore.SendCoreAsync(
            _CreateTestMessage("msg-1", "jobs"),
            _ => throw cause,
            AbortToken
        );

        result.Succeeded.Should().BeFalse();
        result.Exception.Should().BeOfType<MessageSendFailedException>().Which.InnerException.Should().BeSameAs(cause);
    }

    [Fact]
    public void should_return_in_memory_broker_address()
    {
        // when
        var address = _transport.BrokerAddress;

        // then
        address.Name.Should().Be("in_memory");
        address.Endpoint.Should().Be("localhost");
    }

    [Fact]
    public async Task should_send_message_successfully()
    {
        // given
        await _consumerClient.SubscribeAsync(["test-messageName"], AbortToken);

        var received = new TaskCompletionSource<TransportMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _consumerClient.OnMessageCallback = (msg, _) =>
        {
            received.TrySetResult(msg);
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        var listenTask = _StartListening(cts.Token);

        var message = _CreateTestMessage("msg-1", "test-messageName");

        // when
        var result = await _transport.SendAsync(message, AbortToken);

        var receivedMessage = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();
        await listenTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        receivedMessage.Id.Should().Be("msg-1");
    }

    [Fact]
    public async Task should_return_success_result_on_send()
    {
        // given
        await _consumerClient.SubscribeAsync(["test-messageName"], AbortToken);
        var message = _CreateTestMessage("msg-1", "test-messageName");

        // when
        var result = await _transport.SendAsync(message, AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        result.Exception.Should().BeNull();
    }

    [Fact]
    public async Task should_return_success_when_no_subscriber()
    {
        // given — no subscriber registered; real-broker semantics: publish-without-subscriber is a no-op
        var message = _CreateTestMessage("msg-1", "unsubscribed-messageName");

        // when
        var result = await _transport.SendAsync(message, AbortToken);

        // then — message is silently dropped; transport reports success (the send itself did not fail)
        result.Succeeded.Should().BeTrue();
    }

    [Fact]
    public async Task should_support_message_headers()
    {
        // given
        await _consumerClient.SubscribeAsync(["test-messageName"], AbortToken);

        var received = new TaskCompletionSource<TransportMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _consumerClient.OnMessageCallback = (msg, _) =>
        {
            received.TrySetResult(msg);
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        var listenTask = _StartListening(cts.Token);

        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "msg-1",
            [Headers.MessageName] = "test-messageName",
            [Headers.CorrelationId] = "corr-123",
            ["custom-header"] = "custom-value",
        };

        var message = new TransportMessage(headers, ReadOnlyMemory<byte>.Empty);

        // when
        await _transport.SendAsync(message, AbortToken);

        var receivedMessage = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();
        await listenTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        receivedMessage.GetCorrelationId().Should().Be("corr-123");
        receivedMessage.Headers["custom-header"].Should().Be("custom-value");
    }

    [Fact]
    public async Task should_send_message_body()
    {
        // given
        await _consumerClient.SubscribeAsync(["test-messageName"], AbortToken);

        var received = new TaskCompletionSource<TransportMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _consumerClient.OnMessageCallback = (msg, _) =>
        {
            received.TrySetResult(msg);
            return Task.CompletedTask;
        };

        using var cts = new CancellationTokenSource();
        var listenTask = _StartListening(cts.Token);

        var bodyContent = "{\"key\":\"value\"}"u8.ToArray();
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "msg-1",
            [Headers.MessageName] = "test-messageName",
        };
        var message = new TransportMessage(headers, bodyContent);

        // when
        await _transport.SendAsync(message, AbortToken);

        var receivedMessage = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
        await cts.CancelAsync();
        await listenTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        receivedMessage.Body.ToArray().Should().Equal(bodyContent);
    }

    [Fact]
    public async Task should_dispose_without_error()
    {
        // given
        var queueLogger = Substitute.For<ILogger<MemoryQueue>>();
        var transportLogger = Substitute.For<ILogger<InMemoryQueueTransport>>();
        var queue = new MemoryQueue(queueLogger);
        await using var transport = new InMemoryQueueTransport(queue, transportLogger);

        // when
        var action = async () => await transport.DisposeAsync();

        // then
        await action.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_be_thread_safe_for_concurrent_sends()
    {
        // given
        await _consumerClient.SubscribeAsync(["concurrent-messageName"], AbortToken);

        var receivedMessages = new List<TransportMessage>();
        var lockObj = new Lock();
        const int messageCount = 50;
        var tcs = new TaskCompletionSource();
        var count = 0;

        _consumerClient.OnMessageCallback = async (msg, sender) =>
        {
            lock (lockObj)
            {
                receivedMessages.Add(msg);
                count++;
                if (count >= messageCount)
                {
                    tcs.TrySetResult();
                }
            }

            await _consumerClient.CommitAsync(sender);
        };

        using var cts = new CancellationTokenSource();
        var listenTask = Task.Run(
            async () =>
            {
                try
                {
                    await _consumerClient.ListeningAsync(TimeSpan.FromSeconds(30), cts.Token);
                }
                catch (OperationCanceledException) { }
            },
            AbortToken
        );

        // when - send messages concurrently via transport
        var sendTasks = Enumerable
            .Range(0, messageCount)
            .Select(i => _transport.SendAsync(_CreateTestMessage($"msg-{i}", "concurrent-messageName"), AbortToken));

        var results = await Task.WhenAll(sendTasks);

        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
        await cts.CancelAsync();
        await listenTask.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        results.Should().AllSatisfy(r => r.Succeeded.Should().BeTrue());
        receivedMessages.Should().HaveCount(messageCount);
    }

    [Fact]
    public async Task should_deliver_to_exactly_one_competing_worker()
    {
        // given
        var queueLogger = Substitute.For<ILogger<MemoryQueue>>();
        var transportLogger = Substitute.For<ILogger<InMemoryQueueTransport>>();
        var queue = new MemoryQueue(queueLogger);
        await using var transport = new InMemoryQueueTransport(queue, transportLogger);
        await using var worker1 = new InMemoryConsumerClient(queue, "workers", 1, MessageLane.Queue);
        await using var worker2 = new InMemoryConsumerClient(queue, "workers", 1, MessageLane.Queue);

        await worker1.SubscribeAsync(["jobs"], AbortToken);
        await worker2.SubscribeAsync(["jobs"], AbortToken);

        var receivedIds = new ConcurrentQueue<string>();
        var sentinels = 0;
        var sentinelsReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task onMessage(TransportMessage message, object? __)
        {
            receivedIds.Enqueue(message.Id);

            if (
                message.Id.StartsWith("sentinel", StringComparison.Ordinal)
                && Interlocked.Increment(ref sentinels) == 2
            )
            {
                sentinelsReceived.TrySetResult();
            }

            return Task.CompletedTask;
        }

        worker1.OnMessageCallback = onMessage;
        worker2.OnMessageCallback = onMessage;

        using var cts = new CancellationTokenSource();
        var listen1 = Task.Run(
            async () =>
            {
                try
                {
                    await worker1.ListeningAsync(TimeSpan.FromSeconds(5), cts.Token);
                }
                catch (OperationCanceledException) { }
            },
            AbortToken
        );
        var listen2 = Task.Run(
            async () =>
            {
                try
                {
                    await worker2.ListeningAsync(TimeSpan.FromSeconds(5), cts.Token);
                }
                catch (OperationCanceledException) { }
            },
            AbortToken
        );

        // when
        var result = await transport.SendAsync(_CreateTestMessage("job-1", "jobs"), AbortToken);

        // Competing workers take turns, so two sentinels sent after job-1 reach both workers. Each worker's channel is
        // FIFO, so a second copy of job-1 would arrive ahead of its sentinel; waiting for both gives it time to show.
        _ = await transport.SendAsync(_CreateTestMessage("sentinel-1", "jobs"), AbortToken);
        _ = await transport.SendAsync(_CreateTestMessage("sentinel-2", "jobs"), AbortToken);
        await sentinelsReceived.Task.Bounded();
        await cts.CancelAsync();
        await Task.WhenAll(listen1, listen2).WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then
        result.Succeeded.Should().BeTrue();
        receivedIds.Count(id => string.Equals(id, "job-1", StringComparison.Ordinal)).Should().Be(1);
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

    private Task _StartListening(CancellationToken cancellationToken)
    {
        return Task.Run(
            async () =>
            {
                try
                {
                    await _consumerClient.ListeningAsync(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (OperationCanceledException) { }
            },
            AbortToken
        );
    }
}
