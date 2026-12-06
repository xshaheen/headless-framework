// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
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
using NSubstitute.ExceptionExtensions;
using SqsMessage = Amazon.SQS.Model.Message;

namespace Tests;

public sealed class AmazonSqsConsumerClientTests : TestBase
{
    private static IOptions<AmazonSqsMessagingOptions> _CreateOptions()
    {
        return Options.Create(
            new AmazonSqsMessagingOptions
            {
                Region = Amazon.RegionEndpoint.USEast1,
                SqsServiceUrl = "http://localhost:4566",
                SnsServiceUrl = "http://localhost:4566",
            }
        );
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

    private static void _SetPrivateFields(AmazonSqsConsumerClient client, IAmazonSQS sqsClient, string queueUrl)
    {
        var sqsClientField = typeof(AmazonSqsConsumerClient).GetField(
            "_sqsClient",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        sqsClientField!.SetValue(client, sqsClient);

        var queueUrlField = typeof(AmazonSqsConsumerClient).GetField(
            "_queueUrl",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        queueUrlField!.SetValue(client, queueUrl);
    }

    private static void _SetSnsClient(AmazonSqsConsumerClient client, IAmazonSimpleNotificationService snsClient)
    {
        var field = typeof(AmazonSqsConsumerClient).GetField(
            "_snsClient",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        field!.SetValue(client, snsClient);
    }

    private static SemaphoreSlim _GetSemaphore(AmazonSqsConsumerClient client)
    {
        var semaphoreField = typeof(AmazonSqsConsumerClient).GetField(
            "_semaphore",
            BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
        );
        return (SemaphoreSlim)semaphoreField!.GetValue(client)!;
    }

    private static void _AssertLoggedEvent(
        ILogger<AmazonSqsConsumerClient> logger,
        LogLevel level,
        int eventId,
        Exception? exception = null,
        string? messageContains = null
    )
    {
        var matchingCalls = logger
            .ReceivedCalls()
            .Where(call =>
            {
                if (!string.Equals(call.GetMethodInfo().Name, nameof(ILogger.Log), StringComparison.Ordinal))
                {
                    return false;
                }

                var arguments = call.GetArguments();
                return arguments.Length >= 4
                    && arguments[0] is LogLevel loggedLevel
                    && loggedLevel == level
                    && arguments[1] is EventId loggedEventId
                    && loggedEventId.Id == eventId
                    && (exception is null || Equals(arguments[3], exception))
                    && (
                        messageContains is null
                        || arguments[2]?.ToString()?.Contains(messageContains, StringComparison.Ordinal) == true
                    );
            })
            .ToList();

        matchingCalls.Should().ContainSingle();
    }

    private static void _AssertNoErrorLogs(ILogger<AmazonSqsConsumerClient> logger)
    {
        var errorLogs = logger
            .ReceivedCalls()
            .Where(call =>
            {
                if (!string.Equals(call.GetMethodInfo().Name, nameof(ILogger.Log), StringComparison.Ordinal))
                {
                    return false;
                }

                var arguments = call.GetArguments();
                return arguments.Length >= 1 && arguments[0] is LogLevel level && level == LogLevel.Error;
            })
            .ToList();

        errorLogs.Should().BeEmpty();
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
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient(
            "test-group",
            1,
            _CreateOptions(),
            logger,
            MessageLane.Queue
        );

        var sqsClient = Substitute.For<IAmazonSQS>();
        _SetPrivateFields(client, sqsClient, string.Empty);

        // when
        await client.SubscribeAsync(["https://sqs.local/orders"], AbortToken);

        // then
        await sqsClient.DidNotReceive().CreateQueueAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sqsClient.DidNotReceive().CreateQueueAsync(Arg.Any<CreateQueueRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_propagate_exact_token_when_queue_intent_fetch()
    {
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient(
            "test-group",
            1,
            _CreateOptions(),
            logger,
            MessageLane.Queue
        );
        var sqsClient = Substitute.For<IAmazonSQS>();
        sqsClient
            .GetQueueUrlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GetQueueUrlResponse { QueueUrl = "https://sqs.local/orders" });
        _SetPrivateFields(client, sqsClient, string.Empty);
        using var cts = new CancellationTokenSource();

        await client.FetchMessageNamesAsync(["orders"], cts.Token);

        await sqsClient.Received(1).GetQueueUrlAsync(Arg.Any<string>(), cts.Token);
    }

    [Fact]
    public async Task should_report_an_actionable_queue_lookup_denial()
    {
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("billing", 1, _CreateOptions(), logger, MessageLane.Queue);
        var sqsClient = Substitute.For<IAmazonSQS>();
        var denied = new AmazonSQSException("denied https://user:secret@sqs.example/queue?token=leaked")
        {
            ErrorCode = "AccessDenied",
        };
        sqsClient.GetQueueUrlAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(denied);
        _SetPrivateFields(client, sqsClient, string.Empty);

        var act = async () => await client.FetchMessageNamesAsync(["orders"], AbortToken);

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
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        // A runtime subscription: the only Bus client that creates topology.
        await using var client = new AmazonSqsConsumerClient(
            "billing",
            1,
            _CreateOptions(),
            logger,
            MessageLane.Bus,
            provisionsTopology: true
        );
        var sqsClient = Substitute.For<IAmazonSQS>();
        var snsClient = Substitute.For<IAmazonSimpleNotificationService>();
        var denied = new AmazonSimpleNotificationServiceException(
            "denied https://user:secret@sns.example/topic?token=leaked"
        )
        {
            ErrorCode = "AccessDenied",
        };
        snsClient.CreateTopicAsync(Arg.Any<CreateTopicRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(denied);
        _SetPrivateFields(client, sqsClient, string.Empty);
        _SetSnsClient(client, snsClient);

        var act = async () => await client.FetchMessageNamesAsync(["orders"], AbortToken);

        var exception = await act.Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage("*AWS_MESSAGING_PROVISIONING_DENIED*Bus*billing*AccessDenied*sns:CreateTopic*sns:Subscribe*");
        exception.Which.InnerException.Should().BeNull();
        exception.Which.ToString().Should().NotContain("secret").And.NotContain("token=leaked");
    }

    [Fact]
    public async Task should_log_error_when_consume_async_throws_in_concurrent_mode()
    {
        // given
        var options = _CreateOptions();

        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        logger.IsEnabled(LogLevel.Error).Returns(true);
        var errorLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        logger
            .When(l =>
                l.Log(
                    LogLevel.Error,
                    Arg.Is<EventId>(id => id.Id == 4203),
                    Arg.Any<Arg.AnyType>(),
                    Arg.Any<Exception?>(),
                    Arg.Any<Func<Arg.AnyType, Exception?, string>>()
                )
            )
            .Do(_ => errorLogged.TrySetResult());
        await using var client = new AmazonSqsConsumerClient("test-group", 1, options, logger);

        var exceptionThrown = new InvalidOperationException("Test exception");

        // Configure callback to throw
        client.OnMessageCallback = (_, _) => throw exceptionThrown;

        // Create mock SQS client
        var sqsClient = Substitute.For<IAmazonSQS>();

        // Return message only once, then empty
        var receiveCallCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCallCount) == 1)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                new SqsMessage
                                {
                                    Body = "test message",
                                    MessageAttributes = _HeaderBag(
                                        ("headless-msg-id", "msg-1"),
                                        ("headless-msg-name", "TestEvent"),
                                        ("test-key", "test-value")
                                    ),
                                    ReceiptHandle = "test-receipt-handle",
                                },
                            ],
                        }
                    );
                }

                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when - Start listening in background and wait for message processing
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        // The failure is logged from a continuation that runs after the handler releases its permit.
        await errorLogged.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // then - Verify error was logged
        _AssertLoggedEvent(logger, LogLevel.Error, 4203, exceptionThrown);
    }

    [Fact]
    public async Task should_not_attempt_transport_reject_when_consume_callback_fails()
    {
        // given
        var options = _CreateOptions();

        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        logger.IsEnabled(LogLevel.Error).Returns(true);
        var errorLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        logger
            .When(l =>
                l.Log(
                    LogLevel.Error,
                    Arg.Is<EventId>(id => id.Id == 4203),
                    Arg.Any<Arg.AnyType>(),
                    Arg.Any<Exception?>(),
                    Arg.Any<Func<Arg.AnyType, Exception?, string>>()
                )
            )
            .Do(_ => errorLogged.TrySetResult());
        await using var client = new AmazonSqsConsumerClient("test-group", 1, options, logger);

        var consumeException = new InvalidOperationException("Consume failed");

        client.OnMessageCallback = (_, _) => throw consumeException;

        var sqsClient = Substitute.For<IAmazonSQS>();

        var receiveCallCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCallCount) == 1)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                new SqsMessage
                                {
                                    Body = "test message",
                                    MessageAttributes = _HeaderBag(
                                        ("headless-msg-id", "msg-1"),
                                        ("headless-msg-name", "TestEvent"),
                                        ("test-key", "test-value")
                                    ),
                                    ReceiptHandle = "test-receipt-handle",
                                },
                            ],
                        }
                    );
                }

                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        // The failure is logged from a continuation that runs after the handler releases its permit.
        await errorLogged.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // then - Verify only the callback failure was logged. Reject is owned by the framework callback wrapper.
        _AssertLoggedEvent(logger, LogLevel.Error, 4203, consumeException);

        await sqsClient
            .DidNotReceive()
            .ChangeMessageVisibilityAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_delete_invalid_message_structure_without_redelivery()
    {
        // given
        var options = _CreateOptions();

        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        logger.IsEnabled(LogLevel.Error).Returns(true);
        await using var client = new AmazonSqsConsumerClient("test-group", 0, options, logger);

        var messageReceived = false;
        client.OnMessageCallback = (_, _) =>
        {
            messageReceived = true;
            return Task.CompletedTask;
        };

        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsClient = Substitute.For<IAmazonSQS>();

        // Return a message without the header bag once, then empty
        var receiveCallCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCallCount) == 1)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages = [new SqsMessage { Body = "{}", ReceiptHandle = "test-receipt" }],
                        }
                    );
                }

                secondPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        // A second poll proves the loop finished dispatching the first batch.
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // then
        messageReceived.Should().BeFalse("invalid messages should not be processed");

        // Verify error was logged
        _AssertLoggedEvent(logger, LogLevel.Error, 4200, messageContains: "terminally deleted");

        await sqsClient.Received(1).DeleteMessageAsync(Arg.Any<string>(), "test-receipt", Arg.Any<CancellationToken>());
        await sqsClient
            .DidNotReceive()
            .ChangeMessageVisibilityAsync(
                Arg.Any<string>(),
                "test-receipt",
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_wrap_task_in_non_concurrent_mode()
    {
        // given
        var options = _CreateOptions();

        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 0, options, logger); // groupConcurrent = 0

        var callbackExecuted = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackExecuted = true;
            return Task.CompletedTask;
        };

        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsClient = Substitute.For<IAmazonSQS>();

        // Return message only once, then empty
        var receiveCallCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCallCount) == 1)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                new SqsMessage
                                {
                                    Body = "test",
                                    MessageAttributes = _HeaderBag(
                                        ("headless-msg-id", "msg-1"),
                                        ("headless-msg-name", "TestEvent"),
                                        ("key", "value")
                                    ),
                                    ReceiptHandle = "receipt",
                                },
                            ],
                        }
                    );
                }

                secondPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        // A second poll proves the loop finished dispatching the first batch.
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // then
        callbackExecuted.Should().BeTrue("callback should execute in non-concurrent mode");

        // No error logs should be present (callback succeeded synchronously)
        _AssertNoErrorLogs(logger);
    }

    [Fact]
    public async Task should_not_double_release_semaphore_on_exception()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        const int concurrencyLimit = 3;
        await using var client = new AmazonSqsConsumerClient("test-group", concurrencyLimit, _CreateOptions(), logger);

        var semaphore = _GetSemaphore(client);
        var initialCount = semaphore.CurrentCount;

        var exceptionThrown = new InvalidOperationException("Test exception");
        client.OnMessageCallback = (_, _) => throw exceptionThrown;

        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsClient = Substitute.For<IAmazonSQS>();
        var receiveCallCount = 0;
        var receiveResponse = new ReceiveMessageResponse
        {
            Messages =
            [
                new SqsMessage
                {
                    Body = "test",
                    MessageAttributes = _HeaderBag(
                        ("headless-msg-id", "msg-1"),
                        ("headless-msg-name", "TestEvent"),
                        ("key", "value")
                    ),
                    ReceiptHandle = "receipt-1",
                },
            ],
        };

        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCallCount) <= 1)
                {
                    return Task.FromResult(receiveResponse);
                }

                secondPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        // A second poll proves the loop finished dispatching the first batch.
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // Acquiring every permit waits for the fire-and-forget handler to release its own.
        for (var i = 0; i < concurrencyLimit; i++)
        {
            await semaphore.WaitAsync(AbortToken).Bounded();
        }

        semaphore.Release(concurrencyLimit);
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // then - semaphore count should return to initial value
        var finalCount = semaphore.CurrentCount;
        finalCount.Should().Be(initialCount, "semaphore should be released exactly once, not twice");
    }

    [Fact]
    public async Task should_delete_message_on_commit()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var sqsClient = Substitute.For<IAmazonSQS>();
        sqsClient
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DeleteMessageResponse()));

        _SetPrivateFields(client, sqsClient, "http://test-queue");

        const string receiptHandle = "test-receipt-handle-123";

        // when
        await client.CommitAsync(receiptHandle, AbortToken);

        // then
        await sqsClient
            .Received(1)
            .DeleteMessageAsync("http://test-queue", receiptHandle, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_change_visibility_on_reject()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var sqsClient = Substitute.For<IAmazonSQS>();
        _SetPrivateFields(client, sqsClient, "http://test-queue");

        const string receiptHandle = "test-receipt-handle-456";

        // when
        await client.RejectAsync(receiptHandle, AbortToken);

        // then - verify visibility timeout is changed to 3 seconds for retry
        await sqsClient
            .Received(1)
            .ChangeMessageVisibilityAsync("http://test-queue", receiptHandle, 3, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_respect_semaphore_concurrency()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        const int concurrencyLimit = 2;
        await using var client = new AmazonSqsConsumerClient("test-group", concurrencyLimit, _CreateOptions(), logger);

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

            await client.CommitAsync(sender);
        };

        var sqsClient = Substitute.For<IAmazonSQS>();
        var receiveCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var count = Interlocked.Increment(ref receiveCount);
                if (count == 3)
                {
                    // The loop asks for a third message only after it dispatched the second.
                    thirdRequested.TrySetResult();
                }

                if (count <= 4)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                new SqsMessage
                                {
                                    Body = "test",
                                    MessageAttributes = _HeaderBag(
                                        ("headless-msg-id", "msg-1"),
                                        ("headless-msg-name", "TestEvent"),
                                        ("key", "value")
                                    ),
                                    ReceiptHandle = $"receipt-{count}",
                                },
                            ],
                        }
                    );
                }

                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        using var cts = new CancellationTokenSource();
        var listeningTask = Task.Run(
            async () =>
            {
                try
                {
                    await client.ListeningAsync(TimeSpan.FromMilliseconds(50), cts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Expected
                }
            },
            AbortToken
        );

        try
        {
            // The limit is reached and the loop has moved on to a third message: with every slot taken it must be
            // waiting for one, so the semaphore is empty.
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
            await cts.CancelAsync();
            await listeningTask;
        }

        // then - max concurrent reached the limit and did not exceed it
        maxConcurrent.Should().Be(concurrencyLimit);
    }

    [Fact]
    public async Task should_handle_empty_response_gracefully()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var callbackInvoked = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };

        var firstPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsClient = Substitute.For<IAmazonSQS>();
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                firstPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();
        await firstPoll.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // then
        callbackInvoked.Should().BeFalse("callback should not be invoked when no messages");
        _AssertNoErrorLogs(logger);

        // The request asks for a full batch and long-polls.
        await sqsClient
            .Received()
            .ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(r => r.MaxNumberOfMessages == 10 && r.WaitTimeSeconds == 5),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_stop_on_cancellation()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsClient = Substitute.For<IAmazonSQS>();
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                polled.TrySetResult();
                var ct = callInfo.ArgAt<CancellationToken>(1);
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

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
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var logCallbackInvoked = false;
        LogMessageEventArgs? capturedLogArgs = null;
        client.OnLogCallback = args =>
        {
            logCallbackInvoked = true;
            capturedLogArgs = args;
        };

        var sqsClient = Substitute.For<IAmazonSQS>();
        sqsClient
            .DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ReceiptHandleIsInvalidException("Invalid receipt handle"));

        _SetPrivateFields(client, sqsClient, "http://test-queue");

        // when
        await client.CommitAsync("invalid-receipt", AbortToken);

        // then
        logCallbackInvoked.Should().BeTrue();
        capturedLogArgs!.LogType.Should().Be(MqLogType.InvalidIdFormat);
    }

    [Fact]
    public async Task should_handle_message_not_inflight_exception_on_reject()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var logCallbackInvoked = false;
        LogMessageEventArgs? capturedLogArgs = null;
        client.OnLogCallback = args =>
        {
            logCallbackInvoked = true;
            capturedLogArgs = args;
        };

        var sqsClient = Substitute.For<IAmazonSQS>();
        sqsClient
            .ChangeMessageVisibilityAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new MessageNotInflightException("Message not inflight"));

        _SetPrivateFields(client, sqsClient, "http://test-queue");

        // when
        await client.RejectAsync("expired-receipt", AbortToken);

        // then
        logCallbackInvoked.Should().BeTrue();
        capturedLogArgs!.LogType.Should().Be(MqLogType.MessageNotInflight);
    }

    [Fact]
    public async Task should_return_correct_broker_address()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var sqsClient = Substitute.For<IAmazonSQS>();
        _SetPrivateFields(client, sqsClient, "http://sqs.us-east-1.amazonaws.com/123456789/my-queue");

        // when
        var brokerAddress = client.BrokerAddress;

        // then
        brokerAddress.Name.Should().Be("aws_sqs");
        brokerAddress.Endpoint.Should().Be("http://sqs.us-east-1.amazonaws.com/123456789/my-queue");
    }

    [Fact]
    public async Task should_delete_json_deserialization_error_without_redelivery()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        logger.IsEnabled(LogLevel.Error).Returns(true);
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var callbackInvoked = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };

        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsClient = Substitute.For<IAmazonSQS>();
        var receiveCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCount) == 1)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                new SqsMessage { Body = "not valid json {{{", ReceiptHandle = "receipt-json-error" },
                            ],
                        }
                    );
                }

                secondPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        // A second poll proves the loop finished dispatching the first batch.
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        // The fire-and-forget handler holds the only permit until it has finished, so acquiring it waits for the handler.
        await _GetSemaphore(client).WaitAsync(AbortToken).Bounded();
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // then
        callbackInvoked.Should().BeFalse("invalid JSON should not be processed");
        _AssertLoggedEvent(logger, LogLevel.Error, 4200, messageContains: "terminally deleted");

        await sqsClient
            .Received(1)
            .DeleteMessageAsync(Arg.Any<string>(), "receipt-json-error", Arg.Any<CancellationToken>());
        await sqsClient
            .DidNotReceive()
            .ChangeMessageVisibilityAsync(
                Arg.Any<string>(),
                "receipt-json-error",
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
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
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var consumer = new AmazonSqsConsumerClient("group", 0, _CreateOptions(), logger, MessageLane.Queue);
        var sqs = Substitute.For<IAmazonSQS>();
        _SetPrivateFields(consumer, sqs, "http://test/unrelated-default");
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

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        stop.CancelAfter(TimeSpan.FromSeconds(5));
        TransportMessage? observed = null;
        consumer.OnMessageCallback = async (message, settlement) =>
        {
            observed = message;
            await consumer.CommitAsync(settlement, AbortToken);
        };
        sqs.DeleteMessageAsync(sourceQueue, "receipt-bag", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                stop.Cancel();
                return new DeleteMessageResponse();
            });
        sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.ArgAt<CancellationToken>(1).ThrowIfCancellationRequested();
                return new ReceiveMessageResponse
                {
                    Messages =
                    [
                        new SqsMessage
                        {
                            Body = "payload",
                            ReceiptHandle = "receipt-bag",
                            MessageAttributes = attributes,
                        },
                    ],
                };
            });

        try
        {
            await consumer.ListeningAsync(TimeSpan.FromMilliseconds(10), stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

        await sqs.Received(1).DeleteMessageAsync(sourceQueue, "receipt-bag", Arg.Any<CancellationToken>());
        await sqs.DidNotReceive()
            .ChangeMessageVisibilityAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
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
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        logger.IsEnabled(LogLevel.Error).Returns(true);
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);
        var callbackInvoked = false;
        client.OnMessageCallback = (_, _) =>
        {
            callbackInvoked = true;
            return Task.CompletedTask;
        };
        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsClient = Substitute.For<IAmazonSQS>();
        var receiveCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCount) == 1)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                new SqsMessage
                                {
                                    Body = "valid body",
                                    MessageAttributes = _HeaderBag(("headless-msg-name", "TestEvent")),
                                    ReceiptHandle = "receipt-missing-header",
                                },
                            ],
                        }
                    );
                }

                secondPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });
        _SetPrivateFields(client, sqsClient, "http://test");

        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        // A second poll proves the loop finished dispatching the first batch.
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        // The fire-and-forget handler holds the only permit until it has finished, so acquiring it waits for the handler.
        await _GetSemaphore(client).WaitAsync(AbortToken).Bounded();
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        callbackInvoked.Should().BeFalse();
        _AssertLoggedEvent(logger, LogLevel.Error, 4202, messageContains: "terminally deleted");
        await sqsClient.Received(1).DeleteMessageAsync("http://test", "receipt-missing-header", CancellationToken.None);
        await sqsClient
            .DidNotReceive()
            .ChangeMessageVisibilityAsync(
                Arg.Any<string>(),
                "receipt-missing-header",
                Arg.Any<int>(),
                Arg.Any<CancellationToken>()
            );
    }

    // -------------------------------------------------------------------------
    // PauseAsync / ResumeAsync
    // -------------------------------------------------------------------------

    [Fact]
    public async Task pause_async_is_idempotent_when_called_twice()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        // when
        await client.PauseAsync(AbortToken);
        await client.PauseAsync(AbortToken);

        // then — no exception
    }

    [Fact]
    public async Task resume_async_is_noop_when_not_paused()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        // when
        await client.ResumeAsync(AbortToken);

        // then — no exception
    }

    [Fact]
    public async Task pause_async_then_resume_async_completes_full_cycle()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        // when
        await client.PauseAsync(AbortToken);
        await client.ResumeAsync(AbortToken);

        // then — no exception
    }

    [Fact]
    public async Task pause_async_blocks_listening_loop()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var sqsClient = Substitute.For<IAmazonSQS>();
        var receiveCount = 0;
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref receiveCount);
                polled.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when — pause, then start listening
        await client.PauseAsync(AbortToken);

        using var cts = new CancellationTokenSource();
        var listenTask = Task.Run(
            async () =>
            {
                try
                {
                    await client.ListeningAsync(TimeSpan.FromMilliseconds(50), cts.Token);
                }
                catch (OperationCanceledException) { }
            },
            AbortToken
        );

        await Task.Delay(100, AbortToken);
        var countWhilePaused = receiveCount;

        // then — no messages polled while paused
        countWhilePaused.Should().Be(0);

        // cleanup
        await client.ResumeAsync(AbortToken);
        await polled.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();
        await listenTask;

        // after resume, polling should have started
        receiveCount.Should().BePositive();
    }

    [Fact]
    public async Task should_invoke_callback_with_correct_message_headers()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("my-consumer-group", 0, _CreateOptions(), logger);

        TransportMessage? capturedMessage = null;
        object? capturedSender = null;
        client.OnMessageCallback = (msg, sender) =>
        {
            capturedMessage = msg;
            capturedSender = sender;
            return Task.CompletedTask;
        };

        var secondPoll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsClient = Substitute.For<IAmazonSQS>();
        var receiveCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCount) == 1)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                new SqsMessage
                                {
                                    Body = "test body content",
                                    MessageAttributes = _HeaderBag(
                                        ("headless-msg-id", "msg-123"),
                                        ("headless-msg-name", "TestEvent")
                                    ),
                                    ReceiptHandle = "receipt-header-test",
                                },
                            ],
                        }
                    );
                }

                secondPoll.TrySetResult();
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromMilliseconds(10), cts.Token).AsTask();

        // A second poll proves the loop finished dispatching the first batch.
        await secondPoll.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();

        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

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
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        await using var client = new AmazonSqsConsumerClient("my-consumer-group", 0, _CreateOptions(), logger);

        TransportMessage? capturedMessage = null;
        client.OnMessageCallback = (msg, _) =>
        {
            capturedMessage = msg;
            return Task.CompletedTask;
        };

        var sqsClient = Substitute.For<IAmazonSQS>();
        var receiveCount = 0;
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref receiveCount) == 1)
                {
                    return Task.FromResult(
                        new ReceiveMessageResponse
                        {
                            Messages =
                            [
                                new SqsMessage
                                {
                                    Body = "test body content",
                                    MessageAttributes = _HeaderBag(
                                        ("headless-msg-id", "msg-123"),
                                        ("headless-msg-name", "TestEvent"),
                                        ("headless-transport-address", "wire-spoofed")
                                    ),
                                    ReceiptHandle = "receipt-address-test",
                                },
                            ],
                        }
                    );
                }

                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });

        _SetPrivateFields(client, sqsClient, "http://test/queue-url");

        // when
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await client.ListeningAsync(TimeSpan.FromMilliseconds(100), cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected
        }

        // then
        capturedMessage.Should().NotBeNull();
        capturedMessage!.Value.Headers[Headers.TransportAddress].Should().Be("http://test/queue-url");
    }

    [Fact]
    public async Task should_dispose_resources_correctly()
    {
        // given
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        var client = new AmazonSqsConsumerClient("test-group", 1, _CreateOptions(), logger);

        var sqsClient = Substitute.For<IAmazonSQS>();
        _SetPrivateFields(client, sqsClient, "http://test");

        // when
        await client.DisposeAsync();

        // then - should not throw
        sqsClient.Received(1).Dispose();
    }

    [Fact]
    public async Task should_report_each_failed_receive_as_broker_unreachable_and_the_next_successful_receive_as_reachable()
    {
        // given a queue whose first two receives cannot reach the broker
        var logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
        var time = new TimerSignalingFakeTimeProvider();
        await using var client = new AmazonSqsConsumerClient(
            "test-group",
            1,
            _CreateOptions(),
            logger,
            MessageLane.Bus,
            time
        );
        var reports = new ConcurrentQueue<MqLogType>();
        client.AttachCallbacks((_, _) => Task.CompletedTask, log => reports.Enqueue(log.LogType));

        var receives = 0;
        var sqsClient = Substitute.For<IAmazonSQS>();
        sqsClient
            .ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                Interlocked.Increment(ref receives) <= 2
                    ? Task.FromException<ReceiveMessageResponse>(new HttpRequestException("Connection refused"))
                    : Task.FromResult(new ReceiveMessageResponse { Messages = [] })
            );
        _SetPrivateFields(client, sqsClient, "http://test");

        // when the loop retries through the outage and then polls an empty queue twice more
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await time.AdvanceUntilAsync(() => Volatile.Read(ref receives) >= 5, TimeSpan.FromMinutes(1), AbortToken);
        await cts.CancelAsync();
        try
        {
            await listening;
        }
        catch (OperationCanceledException)
        {
            // The caller canceled listening.
        }

        // then only the recovery itself is reported, not every later empty poll
        reports.Should().Equal(MqLogType.BrokerUnreachable, MqLogType.BrokerUnreachable, MqLogType.BrokerReachable);
    }
}
