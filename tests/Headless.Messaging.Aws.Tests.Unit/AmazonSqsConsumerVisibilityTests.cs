// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Reflection;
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

/// <summary>
/// The consumer keeps every unsettled message hidden while it waits for a handler or is handled, stops once the core
/// settles it, drains handlers on shutdown, and gives back what it never handed over.
/// </summary>
public sealed class AmazonSqsConsumerVisibilityTests : TestBase
{
    private const string _QueueUrl = "http://test/queue";

    private readonly TimerSignalingFakeTimeProvider _time = new();
    private readonly IAmazonSQS _sqs = Substitute.For<IAmazonSQS>();
    private readonly ILogger<AmazonSqsConsumerClient> _logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
    private readonly List<ChangeMessageVisibilityBatchRequestEntry[]> _visibilityChanges = [];
    private readonly Lock _visibilityLock = new();
    private readonly SemaphoreSlim _visibilityChanged = new(0);
    private readonly SemaphoreSlim _deleted = new(0);

    public AmazonSqsConsumerVisibilityTests()
    {
        _sqs.ChangeMessageVisibilityBatchAsync(
                Arg.Any<string>(),
                Arg.Any<List<ChangeMessageVisibilityBatchRequestEntry>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                lock (_visibilityLock)
                {
                    _visibilityChanges.Add([.. call.Arg<List<ChangeMessageVisibilityBatchRequestEntry>>()]);
                }

                _visibilityChanged.Release();
                return Task.FromResult(new ChangeMessageVisibilityBatchResponse());
            });
        _sqs.DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _deleted.Release();
                return Task.FromResult(new DeleteMessageResponse());
            });
    }

    [Fact]
    public async Task should_receive_with_the_configured_visibility_and_wait_time()
    {
        // given
        var polled = new TaskCompletionSource<ReceiveMessageRequest>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                polled.TrySetResult(call.Arg<ReceiveMessageRequest>());
                return new ReceiveMessageResponse { Messages = [] };
            });
        await using var client = _CreateClient(concurrency: 1, options =>
        {
            options.VisibilityTimeout = TimeSpan.FromMinutes(2);
            options.ReceiveWaitTime = TimeSpan.FromSeconds(20);
        });
        using var cts = new CancellationTokenSource();

        // when
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        var request = await polled.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        request.VisibilityTimeout.Should().Be(120);
        request.WaitTimeSeconds.Should().Be(20);
        request.MaxNumberOfMessages.Should().Be(10);

        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
    }

    [Fact]
    public async Task should_extend_visibility_of_handled_and_waiting_messages_until_they_are_settled()
    {
        // given: two messages in one receive, a single handler slot, and the first handler held open
        _ReceiveOnce(_Message("receipt-1"), _Message("receipt-2"));
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (message, sender) =>
        {
            if (string.Equals(message.Id, "receipt-1", StringComparison.Ordinal))
            {
                handlerStarted.TrySetResult();
                await finishHandler.Task.Bounded();
            }

            await client.CommitAsync(sender);
        };
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: a third of the 30 s visibility passes
        _time.Advance(TimeSpan.FromSeconds(10));
        await _visibilityChanged.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then: the handled message and the one waiting for the slot are both extended by the full timeout
        var beat = _VisibilityChanges().Single();
        beat.Select(entry => entry.ReceiptHandle).Should().BeEquivalentTo("receipt-1", "receipt-2");
        beat.Should().OnlyContain(entry => entry.VisibilityTimeout == 30);

        // when: both are settled
        finishHandler.TrySetResult();
        await _deleted.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await _deleted.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        _time.Advance(TimeSpan.FromSeconds(10));

        // then: the next beat has nothing left to extend
        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
        _VisibilityChanges().Should().ContainSingle();
    }

    [Fact]
    public async Task should_stop_extending_a_rejected_message()
    {
        // given
        _ReceiveOnce(_Message("receipt-1"));
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (_, sender) =>
        {
            await client.RejectAsync(sender);
            rejected.TrySetResult();
        };
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await rejected.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when
        _time.Advance(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);

        // then: the short reject visibility is not overwritten by a heartbeat
        _VisibilityChanges().Should().BeEmpty();
        await _sqs.Received(1).ChangeMessageVisibilityAsync(_QueueUrl, "receipt-1", 3, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1200, 3)]
    [InlineData(20_500, 21)]
    [InlineData(13 * 3600 * 1000, 43_200)]
    public async Task should_hide_a_delayed_reject_for_its_redelivery_delay(int delayMs, int hiddenSeconds)
    {
        // given
        _ReceiveOnce(_Message("receipt-1"));
        var rejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (_, sender) =>
        {
            // SQS holds the message back itself, so the delivery is released at once rather than held for the delay.
            await client.RejectAsync(sender, TimeSpan.FromMilliseconds(delayMs), AbortToken);
            rejected.TrySetResult();
        };
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();

        // when
        await rejected.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);

        // then: rounded up to whole seconds, never under the plain reject's 3 s nor over SQS's 12 h limit
        await _sqs.Received(1)
            .ChangeMessageVisibilityAsync(_QueueUrl, "receipt-1", hiddenSeconds, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_send_a_reject_only_after_a_concurrent_extension_of_the_same_message_returned()
    {
        // given: a heartbeat call for the message is in flight when the core rejects it
        _ReceiveOnce(_Message("receipt-1"));
        var beatInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishBeat = new TaskCompletionSource<ChangeMessageVisibilityBatchResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _sqs.ChangeMessageVisibilityBatchAsync(
                Arg.Any<string>(),
                Arg.Any<List<ChangeMessageVisibilityBatchRequestEntry>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                beatInFlight.TrySetResult();
                return finishBeat.Task;
            });
        var rejectSentAfterBeat = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sqs.ChangeMessageVisibilityAsync(_QueueUrl, "receipt-1", 3, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                rejectSentAfterBeat.TrySetResult(finishBeat.Task.IsCompleted);
                return Task.FromResult(new ChangeMessageVisibilityResponse());
            });
        var reject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (_, sender) =>
        {
            await reject.Task.Bounded();
            await client.RejectAsync(sender);
        };
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await _WhenReceivedAsync();
        _time.Advance(TimeSpan.FromSeconds(10));
        await beatInFlight.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when
        reject.TrySetResult();
        finishBeat.TrySetResult(new ChangeMessageVisibilityBatchResponse());

        // then: the short reject visibility is the last word
        (await rejectSentAfterBeat.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken)).Should().BeTrue();
        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
    }

    [Fact]
    public async Task should_keep_extending_after_a_service_fault_and_drop_a_message_sqs_refuses()
    {
        // given: two held messages; SQS refuses the first for a reason of the request and fails the second on its side
        _ReceiveOnce(_Message("receipt-refused"), _Message("receipt-retried"));
        _sqs.ChangeMessageVisibilityBatchAsync(
                Arg.Any<string>(),
                Arg.Any<List<ChangeMessageVisibilityBatchRequestEntry>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var entries = call.Arg<List<ChangeMessageVisibilityBatchRequestEntry>>();
                lock (_visibilityLock)
                {
                    _visibilityChanges.Add([.. entries]);
                }

                _visibilityChanged.Release();
                return Task.FromResult(
                    new ChangeMessageVisibilityBatchResponse
                    {
                        Failed =
                        [
                            .. entries.Select(entry => new BatchResultErrorEntry
                            {
                                Id = entry.Id,
                                Code = string.Equals(entry.ReceiptHandle, "receipt-refused", StringComparison.Ordinal)
                                    ? "ReceiptHandleIsInvalid"
                                    : "InternalError",
                                SenderFault = string.Equals(
                                    entry.ReceiptHandle,
                                    "receipt-refused",
                                    StringComparison.Ordinal
                                ),
                            }),
                        ],
                    }
                );
            });
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 2);
        client.OnMessageCallback = async (_, _) =>
        {
            if (Interlocked.Increment(ref started) == 2)
            {
                bothStarted.TrySetResult();
            }

            await held.Task.Bounded();
        };
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: two beats
        _time.Advance(TimeSpan.FromSeconds(10));
        await _visibilityChanged.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        _time.Advance(TimeSpan.FromSeconds(10));
        await _visibilityChanged.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        var beats = _VisibilityChanges();
        beats[0].Select(entry => entry.ReceiptHandle).Should().BeEquivalentTo("receipt-refused", "receipt-retried");
        beats[1].Select(entry => entry.ReceiptHandle).Should().Equal("receipt-retried");

        held.TrySetResult();
        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
    }

    [Fact]
    public async Task should_drain_a_running_handler_before_disposing_the_sqs_client()
    {
        // given
        _ReceiveOnce(_Message("receipt-1"));
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (_, sender) =>
        {
            handlerStarted.TrySetResult();
            await finishHandler.Task.Bounded();
            await client.CommitAsync(sender);
        };
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when
        var shutdown = client.ShutdownAsync(TimeSpan.FromMinutes(1), AbortToken).AsTask();

        // then: shutdown waits for the handler
        shutdown.IsCompleted.Should().BeFalse();
        _sqs.DidNotReceive().Dispose();

        finishHandler.TrySetResult();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await listening.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        Received.InOrder(() =>
        {
            _ = _sqs.DeleteMessageAsync(_QueueUrl, "receipt-1", Arg.Any<CancellationToken>());
            _sqs.Dispose();
        });
    }

    [Fact]
    public async Task should_release_what_is_left_when_a_handler_outlives_the_shutdown_budget()
    {
        // given: three messages, one slot, and a handler that never finishes
        _ReceiveOnce(_Message("receipt-1"), _Message("receipt-2"), _Message("receipt-3"));
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (_, _) =>
        {
            handlerStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, AbortToken);
        };
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: shutdown reaches its drain, which arms the drain's 5 s timer, and the budget runs out
        var drainArmed = _time.WatchForTimer(TimeSpan.FromSeconds(5));
        var clientClosed = _ClientClosed();
        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        await drainArmed.Bounded();
        _time.Advance(TimeSpan.FromSeconds(5));
        await shutdown.Bounded();
        await clientClosed.Bounded();

        // then: the two never handed over and the stuck one are made visible at once, then the client is disposed
        await listening.Bounded();
        var released = _VisibilityChanges()
            .SelectMany(entries => entries)
            .Where(entry => entry.VisibilityTimeout == 0)
            .Select(entry => entry.ReceiptHandle);
        released.Should().BeEquivalentTo("receipt-1", "receipt-2", "receipt-3");
        _sqs.Received(1).Dispose();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task should_end_listening_normally_when_a_receive_is_dispatched_after_the_client_closed(
        byte concurrency
    )
    {
        // given: a loop held between its receive and the dispatch, in the report that the broker is back
        var polls = 0;
        var secondReceive = new TaskCompletionSource<ReceiveMessageResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                Interlocked.Increment(ref polls) == 1
                    ? throw new HttpRequestException("SQS is unreachable")
                    : secondReceive.Task
            );
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var dispatch = new ManualResetEventSlim();
        var handled = false;
        await using var client = _CreateClient(concurrency);
        client.OnMessageCallback = (_, _) =>
        {
            handled = true;
            return Task.CompletedTask;
        };
        client.OnLogCallback = log =>
        {
            if (log.LogType == MqLogType.BrokerReachable)
            {
                received.TrySetResult();
                dispatch.Wait(AbortToken);
            }
        };
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
        await _time.WaitForTimerAsync(
            due => due > TimeSpan.FromSeconds(1) && due <= TimeSpan.FromSeconds(2),
            AbortToken
        );
        _time.Advance(TimeSpan.FromSeconds(2));

        // Answered only now that Advance has returned. A loop that finds its receive already answered runs on inside
        // Advance, on this thread, into the report that blocks until this same thread releases it.
        secondReceive.SetResult(new ReceiveMessageResponse { Messages = [_Message("receipt-1")] });
        await received.Task.Bounded();

        // when: the shutdown budget runs out and the client closes before the loop goes on
        var drainArmed = _time.WatchForTimer(TimeSpan.FromSeconds(5));
        var clientClosed = _ClientClosed();
        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(5), AbortToken).AsTask();
        await drainArmed.Bounded();
        _time.Advance(TimeSpan.FromSeconds(5));
        await shutdown.Bounded();
        await clientClosed.Bounded();
        dispatch.Set();

        // then
        await listening.Bounded();
        handled.Should().BeFalse();
    }

    [Fact]
    public async Task should_return_within_the_timeout_and_close_in_the_background_when_giving_messages_back_hangs()
    {
        // given: a handler that outlasts the drain, so its message is still unsettled when the client closes and gives
        // it back, and SQS never answers that call
        _ReceiveOnce(_Message("receipt-1"));
        var releasing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sqsAnswered = new TaskCompletionSource<ChangeMessageVisibilityBatchResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _sqs.ChangeMessageVisibilityBatchAsync(
                Arg.Any<string>(),
                Arg.Any<List<ChangeMessageVisibilityBatchRequestEntry>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                releasing.TrySetResult();
                return sqsAnswered.Task;
            });
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (_, _) =>
        {
            handlerStarted.TrySetResult();
            await finishHandler.Task;
        };
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
        await handlerStarted.Task.Bounded();
        var clientClosed = _ClientClosed();

        // when: the drain spends the whole budget on the handler
        var drainArmed = _time.WatchForTimer(TimeSpan.FromSeconds(3));
        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(3), AbortToken).AsTask();
        await drainArmed.Bounded();
        _time.Advance(TimeSpan.FromSeconds(3));
        await releasing.Task.Bounded();

        // then: shutdown returns without the 5 s the release itself may take, and the close ends once SQS answers
        try
        {
            await shutdown.Bounded();
            _sqs.DidNotReceive().Dispose();
        }
        finally
        {
            sqsAnswered.TrySetResult(new ChangeMessageVisibilityBatchResponse());
            finishHandler.TrySetResult();
        }

        await clientClosed.Bounded();
        await listening.Bounded();
    }

    [Fact]
    public async Task should_release_the_never_dispatched_messages_when_a_visibility_call_outlasts_the_shutdown_budget()
    {
        // given: three messages, one slot, a handler that never finishes, and a heartbeat extension in flight that
        // holds the visibility gate until the test answers it
        _ReceiveOnce(_Message("receipt-1"), _Message("receipt-2"), _Message("receipt-3"));
        var beatInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishBeat = new TaskCompletionSource<ChangeMessageVisibilityBatchResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _sqs.ChangeMessageVisibilityBatchAsync(
                Arg.Any<string>(),
                Arg.Any<List<ChangeMessageVisibilityBatchRequestEntry>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var entries = call.Arg<List<ChangeMessageVisibilityBatchRequestEntry>>();
                if (entries.TrueForAll(static entry => entry.VisibilityTimeout != 0))
                {
                    beatInFlight.TrySetResult();
                    return finishBeat.Task;
                }

                lock (_visibilityLock)
                {
                    _visibilityChanges.Add([.. entries]);
                }

                return Task.FromResult(new ChangeMessageVisibilityBatchResponse());
            });
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (_, _) =>
        {
            handlerStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, AbortToken);
        };
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        _time.Advance(TimeSpan.FromSeconds(10));
        await beatInFlight.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: shutdown stops receiving while the gate is held, and its 7 s budget runs out on the stuck handler. The
        // budget runs out only once the receive loop has ended or started a release of its own, which waits behind the
        // gate and gives up after 5 s, so the test never depends on which of the two ran first.
        var loopReleaseArmed = _time.WatchForTimer(TimeSpan.FromSeconds(5));
        var drainArmed = _time.WatchForTimer(TimeSpan.FromSeconds(7));
        var clientClosed = _ClientClosed();
        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(7), AbortToken).AsTask();
        await Task.WhenAny(listening, loopReleaseArmed).Bounded();
        await drainArmed.Bounded();
        _time.Advance(TimeSpan.FromSeconds(7));
        finishBeat.TrySetResult(new ChangeMessageVisibilityBatchResponse());
        await shutdown.Bounded();
        await clientClosed.Bounded();
        await listening.Bounded();

        // then: the messages the receive loop never handed over went back with the stuck one, whatever the loop was
        // doing when the budget ran out
        var released = _VisibilityChanges()
            .SelectMany(entries => entries)
            .Where(entry => entry.VisibilityTimeout == 0)
            .Select(entry => entry.ReceiptHandle);
        released.Should().BeEquivalentTo("receipt-1", "receipt-2", "receipt-3");
    }

    [Fact]
    public async Task should_release_an_inline_message_its_handler_gave_up_on_shutdown_with_the_ones_never_handed_over()
    {
        // given: three messages handled inline, one at a time, and a handler that waits until the test ends it
        _ReceiveOnce(_Message("receipt-1"), _Message("receipt-2"), _Message("receipt-3"));
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var giveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 0);
        client.OnMessageCallback = async (_, _) =>
        {
            handlerStarted.TrySetResult();
            await giveUp.Task;
        };
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when: shutdown has stopped receiving and reached its drain, and the handler then gives up its message
        // without settling it
        var drainArmed = _time.WatchForTimer(TimeSpan.FromMinutes(1));
        var shutdown = client.ShutdownAsync(TimeSpan.FromMinutes(1), AbortToken).AsTask();
        await drainArmed.Bounded();
        giveUp.TrySetCanceled(AbortToken);
        await shutdown.Bounded();
        await listening.Bounded();

        // then: the handler's message no longer counts as unsettled, so the loop gives it back itself, and shutdown
        // gives back the two it never handed over
        var released = _VisibilityChanges()
            .SelectMany(entries => entries)
            .Where(entry => entry.VisibilityTimeout == 0)
            .Select(entry => entry.ReceiptHandle);
        released.Should().BeEquivalentTo("receipt-1", "receipt-2", "receipt-3");
    }

    [Fact]
    public async Task should_release_unsettled_messages_on_shutdown_when_a_cancelled_heartbeat_call_never_returns()
    {
        // given: a handler that never finishes, and a heartbeat extension the AWS SDK leaves running once cancelled
        _ReceiveOnce(_Message("receipt-1"));
        var beatInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stuckBeat = new TaskCompletionSource<ChangeMessageVisibilityBatchResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var released = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sqs.ChangeMessageVisibilityBatchAsync(
                Arg.Any<string>(),
                Arg.Any<List<ChangeMessageVisibilityBatchRequestEntry>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                var entry = call.Arg<List<ChangeMessageVisibilityBatchRequestEntry>>().Single();
                if (entry.VisibilityTimeout != 0)
                {
                    beatInFlight.TrySetResult();
                    return stuckBeat.Task;
                }

                released.TrySetResult(entry.ReceiptHandle);
                return Task.FromResult(new ChangeMessageVisibilityBatchResponse());
            });
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1);
        client.OnMessageCallback = async (_, _) =>
        {
            handlerStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, AbortToken);
        };
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), AbortToken).AsTask();
        await handlerStarted.Task.Bounded();
        _time.Advance(TimeSpan.FromSeconds(10));
        await beatInFlight.Task.Bounded();

        // when: the drain spends the budget on the handler
        var drainArmed = _time.WatchForTimer(TimeSpan.FromSeconds(7));
        var clientClosed = _ClientClosed();
        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(7), AbortToken).AsTask();
        await drainArmed.Bounded();
        _time.Advance(TimeSpan.FromSeconds(7));
        await shutdown.Bounded();

        // then: the close does not wait for the stuck call
        (await released.Task.Bounded()).Should().Be("receipt-1");
        await clientClosed.Bounded();
        await listening.Bounded();
    }

    private AmazonSqsConsumerClient _CreateClient(byte concurrency, Action<AmazonSqsMessagingOptions>? configure = null)
    {
        var options = new AmazonSqsMessagingOptions
        {
            Region = "us-east-1",
            SqsServiceUrl = "http://localhost:4566",
            SnsServiceUrl = "http://localhost:4566",
        };
        configure?.Invoke(options);

        var client = new AmazonSqsConsumerClient(
            "orders",
            concurrency,
            Options.Create(options),
            _logger,
            MessageLane.Queue,
            _time
        );
        _SetField(client, "_sqsClient", _sqs);
        _SetField(client, "_queueUrls", ImmutableArray.Create(_QueueUrl));
        return client;
    }

    private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task _WhenReceivedAsync() => _received.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

    private void _ReceiveOnce(params SqsMessage[] messages)
    {
        var received = 0;
        _sqs.ReceiveMessageAsync(Arg.Any<ReceiveMessageRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref received) == 1)
                {
                    return new ReceiveMessageResponse { Messages = [.. messages] };
                }

                // A second poll means the first receive was handed out.
                _received.TrySetResult();
                return new ReceiveMessageResponse { Messages = [] };
            });
    }

    // The message id doubles as the receipt handle, so a callback can tell the messages apart.
    private static SqsMessage _Message(string receiptHandle)
    {
        return new SqsMessage
        {
            Body = "{}",
            ReceiptHandle = receiptHandle,
            MessageAttributes = new Dictionary<string, MessageAttributeValue>(StringComparer.Ordinal)
            {
                [SqsHeaderCodec.AttributeName] = new()
                {
                    DataType = "String",
                    StringValue = JsonSerializer.Serialize(
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            [Headers.MessageId] = receiptHandle,
                            [Headers.MessageName] = "orders",
                        }
                    ),
                },
            },
        };
    }

    private ChangeMessageVisibilityBatchRequestEntry[][] _VisibilityChanges()
    {
        lock (_visibilityLock)
        {
            return [.. _visibilityChanges];
        }
    }

    private static async Task _IgnoreCancellationAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        }
        catch (OperationCanceledException)
        {
            // Expected: the caller cancelled listening.
        }
    }

    private static void _SetField(AmazonSqsConsumerClient client, string name, object value)
    {
        typeof(AmazonSqsConsumerClient)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .SetValue(client, value);
    }

    // Once the drain has spent the shutdown's timeout, the client gives its messages back and closes in the background.
    private Task _ClientClosed()
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sqs.When(sqs => sqs.Dispose()).Do(_ => closed.TrySetResult());
        return closed.Task;
    }
}
