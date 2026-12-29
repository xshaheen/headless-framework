// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Headless.Messaging.Transport;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqsMessage = Amazon.SQS.Model.Message;

namespace Tests;

public sealed class AmazonSqsConsumerClientTests : TestBase
{
    private readonly IAmazonSQS _sqs = Substitute.For<IAmazonSQS>();
    private readonly RecordingLoggerProvider _logs = new();

    protected override ValueTask DisposeAsyncCore()
    {
        _logs.Dispose();
        return base.DisposeAsyncCore();
    }

    private static IOptions<AmazonSqsMessagingOptions> _CreateOptions()
    {
        return Options.Create(
            new AmazonSqsMessagingOptions
            {
                Region = "us-east-1",
                SqsServiceUrl = "http://localhost:4566",
                SnsServiceUrl = "http://localhost:4566",
            }
        );
    }

    private AmazonSqsConsumerClient _CreateClientWithSqs(
        string subscriptionName = "test-group",
        byte concurrency = 1,
        MessageLane lane = MessageLane.Bus,
        string queueUrl = "http://test",
        TimeProvider? timeProvider = null,
        bool provisionsTopology = false,
        Action<LogLevel, EventId>? onLog = null,
        IAmazonSimpleNotificationService? snsClient = null,
        bool attachSqs = true
    )
    {
        ILogger<AmazonSqsConsumerClient> logger = _logs.CreateLogger<AmazonSqsConsumerClient>();
        if (onLog is not null)
        {
            logger = new SignalingLogger<AmazonSqsConsumerClient>(logger, onLog);
        }

        var client = new AmazonSqsConsumerClient(
            subscriptionName,
            concurrency,
            _CreateOptions(),
            logger,
            lane,
            timeProvider,
            provisionsTopology: provisionsTopology
        );

        if (attachSqs)
        {
            _SetField(client, "_sqsClient", _sqs);
            _SetField(client, "_queueUrl", queueUrl);
        }

        if (snsClient is not null)
        {
            _SetField(client, "_snsClient", snsClient);
        }

        return client;
    }

    // The envelope both lanes receive: the body as published, and the headers in one bag attribute (raw delivery on
    // the Bus lane).
    private static Dictionary<string, Amazon.SQS.Model.MessageAttributeValue> _HeaderBag(
        params (string Name, string? Value)[] headers
    )
    {
        return new(StringComparer.Ordinal)
        {
            [SqsHeaderCodec.AttributeName] = new()
            {
                DataType = "String",
                StringValue = JsonSerializer.Serialize(
                    headers.ToDictionary(h => h.Name, h => h.Value, StringComparer.Ordinal)
                ),
            },
        };
    }

    private static SqsMessage _ValidMessage(
        string receiptHandle = "test-receipt-handle",
        string body = "test",
        string messageId = "msg-1",
        params (string Name, string? Value)[] extraHeaders
    )
    {
        return new SqsMessage
        {
            Body = body,
            MessageAttributes = _HeaderBag([
                ("headless-msg-id", messageId),
                ("headless-msg-name", "TestEvent"),
                .. extraHeaders,
            ]),
            ReceiptHandle = receiptHandle,
        };
    }

    private Task _StubSingleBatch(params SqsMessage[] messages)
    {
        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiveCount = 0;
        _sqs.ReceiveMessageAsync(default(ReceiveMessageRequest)!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                if (Interlocked.Increment(ref receiveCount) == 1)
                {
                    return Task.FromResult(new ReceiveMessageResponse { Messages = [.. messages] });
                }

                secondPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        return secondPoll.Task;
    }

    private async Task _RunListeningUntilAsync(
        AmazonSqsConsumerClient client,
        Func<Task> waitUntil,
        TimeSpan? pollingDelay = null,
        CancellationToken? cancellationToken = null
    )
    {
        var ct = cancellationToken ?? AbortToken;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var listening = client.ListeningAsync(pollingDelay ?? TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        try
        {
            await waitUntil();
        }
        finally
        {
            await cts.CancelAsync();

            try
            {
                await listening;
            }
            catch (OperationCanceledException)
            {
                // Expected when stopping the listening loop.
            }
        }
    }

    private static (Task Logged, Action<LogLevel, EventId> OnLog) _SignalOnLog(LogLevel level, int eventId)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (tcs.Task, (loggedLevel, loggedId) =>
        {
            if (loggedLevel == level && loggedId.Id == eventId)
            {
                tcs.TrySetResult();
            }
        });
    }

    private Task _RunListeningUntilAsync(
        AmazonSqsConsumerClient client,
        Task signal,
        int drainPermits = 0,
        TimeSpan? pollingDelay = null,
        CancellationToken? cancellationToken = null
    )
    {
        var ct = cancellationToken ?? AbortToken;
        return _RunListeningUntilAsync(
            client,
            async () =>
            {
                await signal.WaitAsync(TimeSpan.FromSeconds(10), ct);
                if (drainPermits > 0)
                {
                    var semaphore = _GetSemaphore(client);
                    for (var i = 0; i < drainPermits; i++)
                    {
                        await semaphore.WaitAsync(ct).Bounded();
                    }

                    semaphore.Release(drainPermits);
                }
            },
            pollingDelay,
            ct
        );
    }

    private static void _SetField(AmazonSqsConsumerClient client, string name, object value)
    {
        typeof(AmazonSqsConsumerClient)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .SetValue(client, value);
    }

    private static SemaphoreSlim _GetSemaphore(AmazonSqsConsumerClient client)
    {
        var semaphoreField = typeof(AmazonSqsConsumerClient).GetField(
            "_semaphore",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        return (SemaphoreSlim)semaphoreField!.GetValue(client)!;
    }

    private void _AssertLoggedEvent(
        LogLevel level,
        int eventId,
        Exception? exception = null,
        string? messageContains = null
    )
    {
        _logs
            .Entries.Where(e =>
                e.Level == level
                && e.EventId.Id == eventId
                && (exception is null || Equals(e.Exception, exception))
                && (messageContains is null || e.Message.Contains(messageContains, StringComparison.Ordinal))
            )
            .Should()
            .ContainSingle();
    }

    private void _AssertNoErrorLogs()
    {
        _logs.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Theory]
    [InlineData(0, 30_000)]
    [InlineData(500, 26_250)]
    [InlineData(1000, 22_500)]
    public void should_generate_retry_jitter_within_thirty_second_ceiling(int jitterPermille, int expectedMilliseconds)
    {
        var delay = AmazonSqsConsumerClient.CalculateNextBackoff(TimeSpan.FromSeconds(30), jitterPermille);

        delay
            .Should()
            .Be(TimeSpan.FromMilliseconds(expectedMilliseconds))
            .And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task should_not_create_group_queue_when_queue_intent_subscribe()
    {
        // given
        await using var client = _CreateClientWithSqs(lane: MessageLane.Queue, queueUrl: string.Empty);

        // when
        await client.SubscribeAsync(["https://sqs.local/orders"], AbortToken);

        // then
        await _sqs.DidNotReceiveWithAnyArgs().CreateQueueAsync(default(string)!, AbortToken);
        await _sqs.DidNotReceiveWithAnyArgs().CreateQueueAsync(default(CreateQueueRequest)!, AbortToken);
    }

    [Fact]
    public async Task should_propagate_exact_token_when_queue_intent_fetch()
    {
        await using var client = _CreateClientWithSqs(lane: MessageLane.Queue, queueUrl: string.Empty);
        _sqs.GetQueueUrlAsync(default(string)!, AbortToken)
            .ReturnsForAnyArgs(new GetQueueUrlResponse { QueueUrl = "https://sqs.local/orders" });
        using var cts = new CancellationTokenSource();

        await client.FetchMessageNamesAsync(["orders"], cts.Token);

        await _sqs.Received(1).GetQueueUrlAsync(Arg.Any<string>(), cts.Token);
    }

    [Fact]
    public async Task should_report_an_actionable_queue_lookup_denial()
    {
        await using var client = _CreateClientWithSqs("billing", lane: MessageLane.Queue, queueUrl: string.Empty);
        var denied = new AmazonSQSException("denied https://user:secret@sqs.example/queue?token=leaked")
        {
            ErrorCode = "AccessDenied",
        };
        _sqs.GetQueueUrlAsync(default(string)!, AbortToken)
            .ReturnsForAnyArgs(_ => Task.FromException<GetQueueUrlResponse>(denied));

        var act = async () => _ = await client.FetchMessageNamesAsync(["orders"], AbortToken);

        var exception = await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage(
                "*AWS_MESSAGING_PROVISIONING_DENIED*Queue*billing*AccessDenied*sqs:GetQueueUrl*resources provision*"
            );
        exception.Which.InnerException.Should().BeNull();
        exception.Which.ToString().Should().NotContain("secret").And.NotContain("token=leaked");
    }

    [Fact]
    public async Task should_report_actionable_bus_provisioning_denial()
    {
        var snsClient = Substitute.For<IAmazonSimpleNotificationService>();
        var denied = new AmazonSimpleNotificationServiceException(
            "denied https://user:secret@sns.example/topic?token=leaked"
        )
        {
            ErrorCode = "AccessDenied",
        };
        snsClient
            .CreateTopicAsync(default(CreateTopicRequest)!, AbortToken)
            .ReturnsForAnyArgs(_ => Task.FromException<CreateTopicResponse>(denied));
        // A runtime subscription: the only Bus client that creates topology.
        await using var client = _CreateClientWithSqs(
            "billing",
            lane: MessageLane.Bus,
            queueUrl: string.Empty,
            provisionsTopology: true,
            snsClient: snsClient
        );

        var act = async () => _ = await client.FetchMessageNamesAsync(["orders"], AbortToken);

        var exception = await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*AWS_MESSAGING_PROVISIONING_DENIED*Bus*billing*AccessDenied*sns:CreateTopic*sns:Subscribe*");
        exception.Which.InnerException.Should().BeNull();
        exception.Which.ToString().Should().NotContain("secret").And.NotContain("token=leaked");
    }

    [Fact]
    public async Task should_log_error_when_consume_async_throws_in_concurrent_mode()
    {
        var (errorLogged, onLog) = _SignalOnLog(LogLevel.Error, 4203);
        await using var client = _CreateClientWithSqs(onLog: onLog);
        var exceptionThrown = new InvalidOperationException("Test exception");
        client.OnMessageCallback = (_, _) => throw exceptionThrown;
        _ = _StubSingleBatch(_ValidMessage(body: "test message", extraHeaders: [("test-key", "test-value")]));

        // The failure is logged from a continuation that runs after the handler releases its permit.
        await _RunListeningUntilAsync(client, errorLogged);

        _AssertLoggedEvent(LogLevel.Error, 4203, exceptionThrown);
    }

    [Fact]
    public async Task should_not_attempt_transport_reject_when_consume_callback_fails()
    {
        var (errorLogged, onLog) = _SignalOnLog(LogLevel.Error, 4203);
        await using var client = _CreateClientWithSqs(onLog: onLog);
        var consumeException = new InvalidOperationException("Consume failed");
        client.OnMessageCallback = (_, _) => throw consumeException;
        _ = _StubSingleBatch(_ValidMessage(body: "test message", extraHeaders: [("test-key", "test-value")]));

        // The failure is logged from a continuation that runs after the handler releases its permit.
        await _RunListeningUntilAsync(client, errorLogged);

        // Only the callback failure was logged; reject is owned by the framework callback wrapper.
        _AssertLoggedEvent(LogLevel.Error, 4203, consumeException);
        await _sqs.DidNotReceiveWithAnyArgs().ChangeMessageVisibilityAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_delete_invalid_message_structure_without_redelivery()
    {
        await using var client = _CreateClientWithSqs(concurrency: 0);
        var messageReceived = false;
        client.OnMessageCallback = (_, _) =>
        {
            messageReceived = true;
            return Task.CompletedTask;
        };

        // Return a message without the header bag once, then empty.
        var secondPoll = _StubSingleBatch(new SqsMessage { Body = "{}", ReceiptHandle = "test-receipt" });

        // A second poll proves the loop finished dispatching the first batch.
        await _RunListeningUntilAsync(client, secondPoll);

        messageReceived.Should().BeFalse("invalid messages should not be processed");
        _AssertLoggedEvent(LogLevel.Error, 4200, messageContains: "terminally deleted");
        await _sqs.Received(1).DeleteMessageAsync(Arg.Any<string>(), "test-receipt", Arg.Any<CancellationToken>());
        await _sqs.DidNotReceiveWithAnyArgs().ChangeMessageVisibilityAsync(default!, default!, default, AbortToken);
    }

    [Fact]
    public async Task should_not_wrap_task_in_non_concurrent_mode()
    {
        await using var client = _CreateClientWithSqs(concurrency: 0); // groupConcurrent = 0
        var callbackExecuted = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackExecuted = true;
            return Task.CompletedTask;
        };
        var secondPoll = _StubSingleBatch(_ValidMessage("receipt", extraHeaders: [("key", "value")]));

        // A second poll proves the loop finished dispatching the first batch.
        await _RunListeningUntilAsync(client, secondPoll);

        callbackExecuted.Should().BeTrue("callback should execute in non-concurrent mode");
        _AssertNoErrorLogs();
    }

    [Fact]
    public async Task should_not_double_release_semaphore_on_exception()
    {
        const int concurrencyLimit = 3;
        await using var client = _CreateClientWithSqs(concurrency: concurrencyLimit);
        var semaphore = _GetSemaphore(client);
        var initialCount = semaphore.CurrentCount;
        client.OnMessageCallback = (_, _) => throw new InvalidOperationException("Test exception");
        var secondPoll = _StubSingleBatch(_ValidMessage("receipt-1", extraHeaders: [("key", "value")]));

        // Acquiring every permit after the second poll waits for the fire-and-forget handler to release its own.
        await _RunListeningUntilAsync(client, secondPoll, drainPermits: concurrencyLimit);

        semaphore.CurrentCount.Should().Be(initialCount, "semaphore should be released exactly once, not twice");
    }

    [Fact]
    public async Task should_delete_message_on_commit()
    {
        await using var client = _CreateClientWithSqs(queueUrl: "http://test-queue");
        _sqs.DeleteMessageAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(Task.FromResult(new DeleteMessageResponse()));

        await client.CommitAsync("test-receipt-handle-123", AbortToken);

        await _sqs.Received(1)
            .DeleteMessageAsync("http://test-queue", "test-receipt-handle-123", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_change_visibility_on_reject()
    {
        await using var client = _CreateClientWithSqs(queueUrl: "http://test-queue");

        await client.RejectAsync("test-receipt-handle-456", AbortToken);

        // Visibility timeout is changed to 3 seconds for retry.
        await _sqs.Received(1)
            .ChangeMessageVisibilityAsync(
                "http://test-queue",
                "test-receipt-handle-456",
                3,
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_respect_semaphore_concurrency()
    {
        // given
        const int concurrencyLimit = 2;
        await using var client = _CreateClientWithSqs(concurrency: concurrencyLimit);
        var semaphore = _GetSemaphore(client);
        var activeTasks = 0;
        var maxConcurrent = 0;
        var lockObj = new Lock();
        var messagesProcessed = 0;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var limitReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        client.OnMessageCallback = async (_, sender) =>
        {
            lock (lockObj)
            {
                activeTasks++;
                if (activeTasks > maxConcurrent)
                {
                    maxConcurrent = activeTasks;
                }

                if (activeTasks == concurrencyLimit)
                {
                    limitReached.TrySetResult();
                }
            }

            // Held until the test has checked the limit, so a handler beyond it would overlap these.
            await release.Task.Bounded();

            lock (lockObj)
            {
                activeTasks--;
                messagesProcessed++;
                if (messagesProcessed >= 4)
                {
                    tcs.TrySetResult();
                }
            }

            await client.CommitAsync(sender, AbortToken);
        };

        var receiveCount = 0;
        _sqs.ReceiveMessageAsync(default(ReceiveMessageRequest)!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                var count = Interlocked.Increment(ref receiveCount);
                if (count == 3)
                {
                    // The loop asks for a third message only after it dispatched the second.
                    thirdRequested.TrySetResult();
                }

                return Task.FromResult(
                    new ReceiveMessageResponse
                    {
                        Messages =
                            count <= 4 ? [_ValidMessage($"receipt-{count}", extraHeaders: [("key", "value")])] : [],
                    }
                );
            });

        // when
        await _RunListeningUntilAsync(
            client,
            async () =>
            {
                try
                {
                    // The limit is reached and the loop has moved on to a third message: with every slot taken it must
                    // be waiting for one, so the semaphore is empty.
                    await limitReached.Task.Bounded();
                    await thirdRequested.Task.Bounded();
                    semaphore.CurrentCount.Should().Be(0, "every slot is held by a running handler");

                    // Wait for every message; a cap check over no handled messages proves nothing.
                    release.TrySetResult();
                    await tcs.Task.Bounded();
                }
                finally
                {
                    // A failed check must not leave the handlers or the loop pending.
                    release.TrySetResult();
                }
            },
            pollingDelay: TimeSpan.FromMilliseconds(50)
        );

        // then — max concurrent reached the limit and did not exceed it
        maxConcurrent.Should().Be(concurrencyLimit);
    }

    [Fact]
    public async Task should_handle_empty_response_gracefully()
    {
        // given
        await using var client = _CreateClientWithSqs();
        var callbackInvoked = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };

        var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sqs.ReceiveMessageAsync(default(ReceiveMessageRequest)!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                firstPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        // when
        await _RunListeningUntilAsync(client, firstPoll.Task);

        // then
        callbackInvoked.Should().BeFalse("callback should not be invoked when no messages");
        _AssertNoErrorLogs();

        // The request asks for a full batch and long-polls.
        await _sqs.Received()
            .ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(r => r.MaxNumberOfMessages == 10 && r.WaitTimeSeconds == 5),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_stop_on_cancellation()
    {
        // given
        await using var client = _CreateClientWithSqs();
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sqs.ReceiveMessageAsync(default(ReceiveMessageRequest)!, AbortToken)
            .ReturnsForAnyArgs(callInfo =>
            {
                polled.TrySetResult();
                callInfo.ArgAt<CancellationToken>(1).ThrowIfCancellationRequested();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        // when
        using var cts = new CancellationTokenSource();
        var listeningTask = Task.Run(
            async () => await client.ListeningAsync(TimeSpan.FromMilliseconds(100), cts.Token),
            AbortToken
        );

        await polled.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();

        // then
        var act = async () => await listeningTask;
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task should_handle_receipt_handle_invalid_exception_on_commit()
    {
        // given
        await using var client = _CreateClientWithSqs(queueUrl: "http://test-queue");
        LogMessageEventArgs? capturedLogArgs = null;
        client.OnLogCallback = args => capturedLogArgs = args;

        _sqs.DeleteMessageAsync(default!, default!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Task.FromException<DeleteMessageResponse>(new ReceiptHandleIsInvalidException("Invalid receipt handle"))
            );

        // when
        await client.CommitAsync("invalid-receipt", AbortToken);

        // then
        capturedLogArgs.Should().NotBeNull();
        capturedLogArgs!.LogType.Should().Be(MqLogType.InvalidIdFormat);
    }

    [Fact]
    public async Task should_handle_message_not_inflight_exception_on_reject()
    {
        // given
        await using var client = _CreateClientWithSqs(queueUrl: "http://test-queue");
        LogMessageEventArgs? capturedLogArgs = null;
        client.OnLogCallback = args => capturedLogArgs = args;

        _sqs.ChangeMessageVisibilityAsync(default!, default!, default, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Task.FromException<ChangeMessageVisibilityResponse>(
                    new MessageNotInflightException("Message not inflight")
                )
            );

        // when
        await client.RejectAsync("expired-receipt", AbortToken);

        // then
        capturedLogArgs.Should().NotBeNull();
        capturedLogArgs!.LogType.Should().Be(MqLogType.MessageNotInflight);
    }

    [Fact]
    public async Task should_return_correct_broker_address()
    {
        // given
        await using var client = _CreateClientWithSqs(
            queueUrl: "http://sqs.us-east-1.amazonaws.com/123456789/my-queue"
        );

        // when
        var brokerAddress = client.BrokerAddress;

        // then
        brokerAddress.Name.Should().Be("aws_sqs");
        brokerAddress.Endpoint.Should().Be("http://sqs.us-east-1.amazonaws.com/123456789/my-queue");
    }

    [Fact]
    public async Task should_report_broker_address_for_queue_lane_before_and_after_subscribe()
    {
        await using var client = _CreateClientWithSqs(lane: MessageLane.Queue, queueUrl: string.Empty);

        client.BrokerAddress.Name.Should().Be("aws_sqs");
        client.BrokerAddress.Endpoint.Should().Be("localhost:4566");

        const string queueUrl = "https://sqs.us-east-1.amazonaws.com/123456789/queue-orders";
        await client.SubscribeAsync([queueUrl], AbortToken);

        client.BrokerAddress.Name.Should().Be("aws_sqs");
        client.BrokerAddress.Endpoint.Should().Be(queueUrl);
    }

    [Fact]
    public async Task should_retry_resolving_bus_queue_url_when_first_attempt_fails()
    {
        await using var client = _CreateClientWithSqs(lane: MessageLane.Bus, queueUrl: string.Empty);
        var attempts = 0;
        _sqs.GetQueueUrlAsync("bus-test-group", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    return Task.FromException<GetQueueUrlResponse>(new AmazonSQSException("transient"));
                }

                return Task.FromResult(new GetQueueUrlResponse { QueueUrl = "https://sqs.local/1/bus-test-group" });
            });

        await FluentActions
            .Awaiting(() => client.SubscribeAsync(["TestEvent"], AbortToken).AsTask())
            .Should()
            .ThrowAsync<Exception>();

        await client.SubscribeAsync(["TestEvent"], AbortToken);

        await _sqs.Received(2).GetQueueUrlAsync("bus-test-group", Arg.Any<CancellationToken>());
        client.BrokerAddress.Endpoint.Should().Be("https://sqs.local/1/bus-test-group");
    }

    [Fact]
    public async Task should_not_create_sns_client_when_bus_listening_starts()
    {
        await using var client = _CreateClientWithSqs(lane: MessageLane.Bus, queueUrl: "https://sqs.local/1/bus-test");
        _sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromCanceled<ReceiveMessageResponse>(call.Arg<CancellationToken>()));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await FluentActions
            .Awaiting(() => client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask())
            .Should()
            .ThrowAsync<OperationCanceledException>();

        var snsClient = typeof(AmazonSqsConsumerClient)
            .GetField("_snsClient", BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .GetValue(client);
        snsClient.Should().BeNull();
    }

    [Fact]
    public async Task should_delete_json_deserialization_error_without_redelivery()
    {
        await using var client = _CreateClientWithSqs();
        var callbackInvoked = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };
        var secondPoll = _StubSingleBatch(
            new SqsMessage { Body = "not valid json {{{", ReceiptHandle = "receipt-json-error" }
        );

        // Second poll proves dispatch finished; acquiring the permit waits for the fire-and-forget handler.
        await _RunListeningUntilAsync(client, secondPoll, drainPermits: 1);

        callbackInvoked.Should().BeFalse("invalid JSON should not be processed");
        _AssertLoggedEvent(LogLevel.Error, 4200, messageContains: "terminally deleted");
        await _sqs.Received(1)
            .DeleteMessageAsync(Arg.Any<string>(), "receipt-json-error", Arg.Any<CancellationToken>());
        await _sqs.DidNotReceiveWithAnyArgs().ChangeMessageVisibilityAsync(default!, default!, default, AbortToken);
    }

    [Theory]
    [InlineData("flat-attributes", false)]
    [InlineData("unkeyed-bag", true)]
    [InlineData("custom-prefix", true)]
    [InlineData("version-prefix", true)]
    [InlineData("bag", true)]
    [InlineData("invalid-json", false)]
    [InlineData("mixed", false)]
    [InlineData("unknown-envelope-missing-identity", false)]
    [InlineData("array", false)]
    [InlineData("numeric-value", false)]
    [InlineData("duplicate", false)]
    [InlineData("reserved", false)]
    [InlineData("blank-key", false)]
    [InlineData("missing-identity", false)]
    [InlineData("wrong-type", false)]
    public async Task should_decode_or_terminally_settle_queue_header_bags(string encoding, bool valid)
    {
        const string sourceQueue = "http://test/actual-source.fifo";
        await using var consumer = _CreateClientWithSqs(
            "group",
            concurrency: 0,
            lane: MessageLane.Queue,
            queueUrl: "http://test/unrelated-default"
        );
        await consumer.SubscribeAsync([sourceQueue], AbortToken);
        var headers = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [Headers.MessageId] = "message-1",
            [Headers.MessageName] = "orders.fifo",
            [Headers.RoutingAffinityKey] = "order-42",
            ["business"] = "preserved",
            ["nullable"] = null,
        };
        var applicationHeader = encoding switch
        {
            "custom-prefix" => "headless-aws-headers-custom",
            "version-prefix" => "headless-aws-headers-v2",
            _ => null,
        };
        if (encoding is "unkeyed-bag" or "custom-prefix" or "version-prefix")
        {
            headers.Remove(Headers.RoutingAffinityKey);
        }

        if (applicationHeader is not null)
        {
            headers[applicationHeader] = "application-value";
        }

        var json = encoding switch
        {
            "invalid-json" => "{",
            "array" => "[]",
            "numeric-value" => "{\"number\":42}",
            "duplicate" => "{\"same\":\"a\",\"same\":\"b\"}",
            "reserved" => "{\"headless-aws-headers-v1\":null}",
            "blank-key" => JsonSerializer.Serialize(
                new Dictionary<string, string?>(headers, StringComparer.Ordinal) { [Headers.RoutingAffinityKey] = " " }
            ),
            "missing-identity" => JsonSerializer.Serialize(
                new Dictionary<string, string?>(StringComparer.Ordinal) { [Headers.RoutingAffinityKey] = "order-42" }
            ),
            _ => JsonSerializer.Serialize(headers),
        };
        var attributes = new Dictionary<string, Amazon.SQS.Model.MessageAttributeValue>(StringComparer.Ordinal)
        {
            [
                string.Equals(encoding, "unknown-envelope-missing-identity", StringComparison.Ordinal)
                    ? "headless-aws-headers-v2"
                    : "headless-aws-headers-v1"
            ] = new()
            {
                DataType = string.Equals(encoding, "wrong-type", StringComparison.Ordinal) ? "Number" : "String",
                StringValue = json,
            },
        };
        if (string.Equals(encoding, "flat-attributes", StringComparison.Ordinal))
        {
            attributes = headers
                .Where(pair => pair.Value is not null)
                .ToDictionary(
                    pair => pair.Key,
                    pair => new Amazon.SQS.Model.MessageAttributeValue
                    {
                        DataType = "String",
                        StringValue = pair.Value,
                    },
                    StringComparer.Ordinal
                );
        }

        if (string.Equals(encoding, "mixed", StringComparison.Ordinal))
        {
            attributes[Headers.MessageId] = new() { DataType = "String", StringValue = "other" };
        }

        TransportMessage? observed = null;
        consumer.OnMessageCallback = async (message, settlement) =>
        {
            observed = message;
            await consumer.CommitAsync(settlement, AbortToken);
        };
        var secondPoll = _StubSingleBatch(
            new SqsMessage
            {
                Body = "payload",
                ReceiptHandle = "receipt-bag",
                MessageAttributes = attributes,
            }
        );

        await _RunListeningUntilAsync(consumer, secondPoll);

        await _sqs.Received(1).DeleteMessageAsync(sourceQueue, "receipt-bag", Arg.Any<CancellationToken>());
        await _sqs.DidNotReceiveWithAnyArgs().ChangeMessageVisibilityAsync(default!, default!, default, AbortToken);
        if (valid)
        {
            observed.Should().NotBeNull();
            var delivered = observed!.Value;
            delivered.RoutingAffinityKey.Should().Be(headers.GetValueOrDefault(Headers.RoutingAffinityKey));
            Encoding.UTF8.GetString(delivered.Body.Span).Should().Be("payload");
            delivered.Headers["business"].Should().Be("preserved");
            if (applicationHeader is not null)
            {
                delivered.Headers[applicationHeader].Should().Be("application-value");
            }

            delivered.Headers.Should().ContainKey("nullable").WhoseValue.Should().BeNull();
        }
        else
        {
            observed.Should().BeNull();
        }
    }

    [Fact]
    public async Task should_delete_missing_required_headers_without_redelivery()
    {
        await using var client = _CreateClientWithSqs();
        var callbackInvoked = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };
        var secondPoll = _StubSingleBatch(
            new SqsMessage
            {
                Body = "valid body",
                MessageAttributes = _HeaderBag(("headless-msg-name", "TestEvent")),
                ReceiptHandle = "receipt-missing-header",
            }
        );

        // Second poll proves dispatch finished; acquiring the permit waits for the fire-and-forget handler.
        await _RunListeningUntilAsync(client, secondPoll, drainPermits: 1);

        callbackInvoked.Should().BeFalse();
        _AssertLoggedEvent(LogLevel.Error, 4202, messageContains: "terminally deleted");
        await _sqs.Received(1).DeleteMessageAsync("http://test", "receipt-missing-header", CancellationToken.None);
        await _sqs.DidNotReceiveWithAnyArgs().ChangeMessageVisibilityAsync(default!, default!, default, AbortToken);
    }

    // -------------------------------------------------------------------------
    // PauseAsync / ResumeAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task pause_async_is_idempotent_when_called_twice()
    {
        await using var client = _CreateClientWithSqs(attachSqs: false);
        await client.PauseAsync(AbortToken);
        await client.PauseAsync(AbortToken);
    }

    [Fact]
    public async Task resume_async_is_noop_when_not_paused()
    {
        await using var client = _CreateClientWithSqs(attachSqs: false);
        await client.ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task pause_async_then_resume_async_completes_full_cycle()
    {
        await using var client = _CreateClientWithSqs(attachSqs: false);
        await client.PauseAsync(AbortToken);
        await client.ResumeAsync(AbortToken);
    }

    [Fact]
    public async Task pause_async_blocks_listening_loop()
    {
        // given
        await using var client = _CreateClientWithSqs();
        var receiveCount = 0;
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sqs.ReceiveMessageAsync(default(ReceiveMessageRequest)!, AbortToken)
            .ReturnsForAnyArgs(_ =>
            {
                Interlocked.Increment(ref receiveCount);
                polled.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        // when — pause, then start listening
        await client.PauseAsync(AbortToken);
        await _RunListeningUntilAsync(
            client,
            async () =>
            {
                // real-wait: a negative check: a paused client polls nothing, so there is nothing to await
                await Task.Delay(100, AbortToken);
                // then — no messages polled while paused
                Volatile.Read(ref receiveCount).Should().Be(0);

                await client.ResumeAsync(AbortToken);
                await polled.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
            },
            pollingDelay: TimeSpan.FromMilliseconds(50)
        );

        // after resume, polling should have started
        receiveCount.Should().BePositive();
    }

    [Fact]
    public async Task should_invoke_callback_with_correct_message_headers()
    {
        // given
        await using var client = _CreateClientWithSqs("my-consumer-group", concurrency: 0);
        TransportMessage? capturedMessage = null;
        object? capturedSender = null;
        client.OnMessageCallback = (msg, sender) =>
        {
            capturedMessage = msg;
            capturedSender = sender;
            return Task.CompletedTask;
        };

        var secondPoll = _StubSingleBatch(
            _ValidMessage("receipt-header-test", "test body content", messageId: "msg-123")
        );

        // when — a second poll proves the loop finished dispatching the first batch.
        await _RunListeningUntilAsync(client, secondPoll);

        // then
        capturedMessage.Should().NotBeNull();
        // The consumer identity is stamped by the messaging core once the delivery is routed, never by the transport.
        capturedMessage!.Value.Headers.Should().NotContainKey(Headers.ConsumerIdentity);
        capturedMessage.Value.Headers.Should().ContainKey("headless-msg-id");
        capturedMessage.Value.Headers["headless-msg-id"].Should().Be("msg-123");
        capturedMessage.Value.Headers.Should().ContainKey("headless-msg-name");
        capturedMessage.Value.Headers["headless-msg-name"].Should().Be("TestEvent");
        capturedSender.Should().BeOfType<InflightSqsMessage>();
        var inflight = (InflightSqsMessage)capturedSender!;
        inflight.QueueUrl.Should().Be("http://test");
        inflight.ReceiptHandle.Should().Be("receipt-header-test");
    }

    [Fact]
    public async Task should_stamp_queue_url_as_transport_address_when_wire_attribute_spoofs_it()
    {
        // given
        await using var client = _CreateClientWithSqs(
            "my-consumer-group",
            concurrency: 0,
            queueUrl: "http://test/queue-url"
        );
        TransportMessage? capturedMessage = null;
        client.OnMessageCallback = (msg, _) =>
        {
            capturedMessage = msg;
            return Task.CompletedTask;
        };

        var secondPoll = _StubSingleBatch(
            _ValidMessage(
                "receipt-address-test",
                "test body content",
                messageId: "msg-123",
                extraHeaders: [("headless-transport-address", "wire-spoofed")]
            )
        );

        // when
        await _RunListeningUntilAsync(client, secondPoll);

        // then
        capturedMessage.Should().NotBeNull();
        capturedMessage!.Value.Headers[Headers.TransportAddress].Should().Be("http://test/queue-url");
    }

    [Fact]
    public async Task should_dispose_resources_correctly()
    {
        // given
        var client = _CreateClientWithSqs();

        // when
        await client.DisposeAsync();

        // then — should not throw
        _sqs.Received(1).Dispose();
    }

    [Fact]
    public async Task should_report_each_failed_receive_as_broker_unreachable_and_the_next_successful_receive_as_reachable()
    {
        // given a queue whose first two receives cannot reach the broker
        var time = new TimerSignalingFakeTimeProvider();
        await using var client = _CreateClientWithSqs(timeProvider: time);
        var reports = new ConcurrentQueue<MqLogType>();
        client.AttachCallbacks((_, _) => Task.CompletedTask, log => reports.Enqueue(log.LogType));

        var receives = 0;
        _sqs.ReceiveMessageAsync(default(ReceiveMessageRequest)!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Interlocked.Increment(ref receives) <= 2
                    ? Task.FromException<ReceiveMessageResponse>(new HttpRequestException("Connection refused"))
                    : Task.FromResult(new ReceiveMessageResponse { Messages = [] })
            );

        // when the loop retries through the outage and then polls an empty queue twice more
        await _RunListeningUntilAsync(
            client,
            () => time.AdvanceUntilAsync(() => Volatile.Read(ref receives) >= 5, TimeSpan.FromMinutes(1), AbortToken),
            pollingDelay: TimeSpan.FromSeconds(1)
        );

        // then only the recovery itself is reported, not every later empty poll
        reports.Should().Equal(MqLogType.BrokerUnreachable, MqLogType.BrokerUnreachable, MqLogType.BrokerReachable);
    }

    [Fact]
    public async Task should_not_report_broker_unreachable_when_receive_fails_with_4xx_refusal()
    {
        var time = new TimerSignalingFakeTimeProvider();
        await using var client = _CreateClientWithSqs(timeProvider: time);
        var reports = new ConcurrentQueue<MqLogType>();
        client.AttachCallbacks((_, _) => Task.CompletedTask, log => reports.Enqueue(log.LogType));

        var receives = 0;
        _sqs.ReceiveMessageAsync(default(ReceiveMessageRequest)!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Interlocked.Increment(ref receives) <= 2
                    ? Task.FromException<ReceiveMessageResponse>(
                        new AmazonServiceException("Access denied")
                        {
                            ErrorCode = "AccessDenied",
                            StatusCode = HttpStatusCode.Forbidden,
                        }
                    )
                    : Task.FromResult(new ReceiveMessageResponse { Messages = [] })
            );

        await _RunListeningUntilAsync(
            client,
            () => time.AdvanceUntilAsync(() => Volatile.Read(ref receives) >= 4, TimeSpan.FromMinutes(1), AbortToken),
            pollingDelay: TimeSpan.FromSeconds(1)
        );

        reports.Should().BeEmpty();
    }

    [Fact]
    public async Task should_clear_broker_unreachable_when_receive_transitions_from_outage_to_4xx_refusal()
    {
        var time = new TimerSignalingFakeTimeProvider();
        await using var client = _CreateClientWithSqs(timeProvider: time);
        var reports = new ConcurrentQueue<MqLogType>();
        client.AttachCallbacks((_, _) => Task.CompletedTask, log => reports.Enqueue(log.LogType));

        var receives = 0;
        _sqs.ReceiveMessageAsync(default(ReceiveMessageRequest)!, AbortToken)
            .ReturnsForAnyArgs(_ =>
                Interlocked.Increment(ref receives) == 1
                    ? Task.FromException<ReceiveMessageResponse>(new HttpRequestException("dns failed"))
                    : Task.FromException<ReceiveMessageResponse>(
                        new AmazonServiceException("Access denied")
                        {
                            ErrorCode = "AccessDenied",
                            StatusCode = HttpStatusCode.Forbidden,
                        }
                    )
            );

        await _RunListeningUntilAsync(
            client,
            () => time.AdvanceUntilAsync(() => Volatile.Read(ref receives) >= 3, TimeSpan.FromMinutes(1), AbortToken),
            pollingDelay: TimeSpan.FromSeconds(1)
        );

        reports.Should().Equal(MqLogType.BrokerUnreachable, MqLogType.BrokerReachable);
    }

    [Fact]
    public async Task should_not_report_an_incomplete_close_when_the_client_never_connected()
    {
        await using var client = _CreateClientWithSqs(attachSqs: false);

        await client.ShutdownAsync(TimeSpan.Zero, AbortToken);

        _logs.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_create_aws_clients_or_resolve_queue_when_connecting_after_shutdown()
    {
        // given: a queue-lane client that has never created SDK clients and a bus-lane client without a resolved URL
        await using var queueClient = _CreateClientWithSqs(lane: MessageLane.Queue, attachSqs: false);
        await using var busClient = _CreateClientWithSqs(lane: MessageLane.Bus, queueUrl: string.Empty);

        await queueClient.ShutdownAsync(TimeSpan.FromSeconds(1), AbortToken);
        await busClient.ShutdownAsync(TimeSpan.FromSeconds(1), AbortToken);

        // when: lifecycle methods enter _ConnectAsync after shutdown completed
        await queueClient.ListeningAsync(TimeSpan.FromMilliseconds(10), AbortToken);
        await queueClient.SubscribeAsync(["https://sqs.local/1/orders"], AbortToken);
        var fetched = await queueClient.FetchMessageNamesAsync(["orders"], AbortToken);
        await busClient.ListeningAsync(TimeSpan.FromMilliseconds(10), AbortToken);

        // then: no SDK clients are leaked and no outbound queue lookup runs
        fetched.Should().BeEmpty();
        _GetField<IAmazonSQS>(queueClient, "_sqsClient").Should().BeNull();
        _GetField<IAmazonSimpleNotificationService>(queueClient, "_snsClient").Should().BeNull();
        await _sqs.DidNotReceiveWithAnyArgs().GetQueueUrlAsync(default(string)!, AbortToken);
        await _sqs.DidNotReceiveWithAnyArgs().CreateQueueAsync(default(CreateQueueRequest)!, AbortToken);
    }

    private static T? _GetField<T>(AmazonSqsConsumerClient client, string name)
        where T : class
    {
        return (T?)
            typeof(AmazonSqsConsumerClient)
                .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                .GetValue(client);
    }
}

file sealed class SignalingLogger<T>(ILogger<T> inner, Action<LogLevel, EventId> onLog) : ILogger<T>
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter
    )
    {
        inner.Log(logLevel, eventId, state, exception, formatter);
        onLog(logLevel, eventId);
    }
}
