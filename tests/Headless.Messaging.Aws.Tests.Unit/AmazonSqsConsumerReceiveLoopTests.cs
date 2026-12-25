// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using Amazon.SQS;
using Amazon.SQS.Model;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqsMessage = Amazon.SQS.Model.Message;

namespace Tests;

/// <summary>
/// Every queue URL has its own receive loop: a long poll on one queue never holds back the messages of another, and a
/// URL added or dropped while listening gains or loses its loop.
/// </summary>
public sealed class AmazonSqsConsumerReceiveLoopTests : TestBase
{
    private const string _BusyUrl = "http://test/busy";
    private const string _EmptyUrl = "http://test/empty";

    private readonly TimerSignalingFakeTimeProvider _time = new();
    private readonly IAmazonSQS _sqs = Substitute.For<IAmazonSQS>();
    private readonly ILogger<AmazonSqsConsumerClient> _logger = Substitute.For<ILogger<AmazonSqsConsumerClient>>();
    private readonly ConcurrentQueue<string> _handled = new();
    private readonly ConcurrentDictionary<string, int> _polls = new(StringComparer.Ordinal);

    // Released on every state change a test waits on, so a wait re-checks its condition when something changed and
    // never on a timer.
    private readonly SemaphoreSlim _changed = new(0);

    public AmazonSqsConsumerReceiveLoopTests()
    {
        _sqs.DeleteMessageAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new DeleteMessageResponse()));
        _sqs.ChangeMessageVisibilityBatchAsync(
                Arg.Any<string>(),
                Arg.Any<List<ChangeMessageVisibilityBatchRequestEntry>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                // NSubstitute records the call before it runs this, so the waiter sees it when it re-checks.
                _changed.Release();
                return Task.FromResult(new ChangeMessageVisibilityBatchResponse());
            });
    }

    [Fact]
    public async Task should_dispatch_a_busy_queue_without_waiting_for_the_long_poll_of_an_empty_one()
    {
        // given: the empty queue's long poll never returns, and the busy queue has one message
        _ReceiveHangingUntilCancelled(_EmptyUrl);
        _ReceiveOnce(_BusyUrl, "busy-1");
        await using var client = _CreateClient(concurrency: 1, _EmptyUrl, _BusyUrl);
        client.OnMessageCallback = _CommitAndRecord(client);
        using var cts = new CancellationTokenSource();

        // when
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();

        // then
        await _WaitForHandledAsync(1);
        _handled.Should().Equal("busy-1");

        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
    }

    [Fact]
    public async Task should_keep_receiving_from_the_other_queues_while_one_queue_backs_off_after_a_failure()
    {
        // given
        _sqs.ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(request => request.QueueUrl == _EmptyUrl),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<ReceiveMessageResponse>>(_ => throw new AmazonSQSException("boom"));
        _ReceiveOnce(_BusyUrl, "busy-1");
        await using var client = _CreateClient(concurrency: 1, _EmptyUrl, _BusyUrl);
        client.OnMessageCallback = _CommitAndRecord(client);
        using var cts = new CancellationTokenSource();

        // when
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();

        // then: the failing queue's backoff does not discard or delay the busy queue's receive
        await _WaitForHandledAsync(1);
        _handled.Should().Equal("busy-1");

        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
    }

    [Fact]
    public async Task should_end_listening_naming_resources_provision_when_a_queue_is_deleted_while_listening()
    {
        // given: one queue was deleted, and the other is waiting on a long poll
        _ReceiveHangingUntilCancelled(_BusyUrl);
        _sqs.ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(request => request.QueueUrl == _EmptyUrl),
                Arg.Any<CancellationToken>()
            )
            .Returns<Task<ReceiveMessageResponse>>(_ =>
                throw new QueueDoesNotExistException("The specified queue does not exist.")
            );
        await using var client = _CreateClient(concurrency: 1, _EmptyUrl, _BusyUrl);

        // when
        var act = async () =>
            await client
                .ListeningAsync(TimeSpan.FromSeconds(1), CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then: no retry brings the queue back, so listening ends for the core to rebuild the subscription
        (await act.Should().ThrowAsync<ResourceProvisioningException>())
            .WithMessage("Amazon SQS queue 'empty' does not exist. Run 'resources provision'*")
            .WithInnerException<QueueDoesNotExistException>();
    }

    [Fact]
    public async Task should_start_a_loop_for_a_queue_url_added_while_listening()
    {
        // given: listening on one queue
        _ReceiveHangingUntilCancelled(_EmptyUrl);
        _ReceiveOnce(_BusyUrl, "busy-1");
        await using var client = _CreateClient(concurrency: 1, _EmptyUrl);
        client.OnMessageCallback = _CommitAndRecord(client);
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await _WaitForPollAsync(_EmptyUrl);

        // when
        await client.SubscribeAsync([_EmptyUrl, _BusyUrl], AbortToken);

        // then
        await _WaitForHandledAsync(1);
        _handled.Should().Equal("busy-1");

        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
    }

    [Fact]
    public async Task should_stop_polling_a_queue_url_dropped_while_listening()
    {
        // given: both queues are empty and idle between polls
        await using var client = _CreateClient(concurrency: 1, _EmptyUrl, _BusyUrl);
        _ReceiveEmpty(_EmptyUrl);
        _ReceiveEmpty(_BusyUrl);
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await _WaitForPollAsync(_EmptyUrl);
        await _WaitForPollAsync(_BusyUrl);

        // when: the empty queue is dropped, then time passes for several poll rounds
        await client.SubscribeAsync([_BusyUrl], AbortToken);
        var emptyPolls = _polls[_EmptyUrl];
        var busyPolls = _polls[_BusyUrl];
        await _time.AdvanceUntilAsync(() => _polls[_BusyUrl] >= busyPolls + 5, TimeSpan.FromSeconds(1), AbortToken);

        // then: at most the poll that was already running when the URL was dropped is made
        _polls[_EmptyUrl].Should().BeLessThanOrEqualTo(emptyPolls + 1);

        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
    }

    [Fact]
    public async Task should_end_every_loop_and_release_unsettled_messages_on_shutdown()
    {
        // given: one queue's message is held by a handler, another queue's long poll is in flight
        _ReceiveHangingUntilCancelled(_EmptyUrl);
        _ReceiveOnce(_BusyUrl, "busy-1");
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var client = _CreateClient(concurrency: 1, _EmptyUrl, _BusyUrl);
        client.OnMessageCallback = async (_, sender) =>
        {
            handlerStarted.TrySetResult();
            await finishHandler.Task.Bounded();
            await client.CommitAsync(sender);
        };

        // The caller never cancels: only shutdown stops listening.
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), CancellationToken.None).AsTask();
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await _WaitForPollAsync(_EmptyUrl);

        // when: shutdown reaches its drain, which arms the drain's timer, while the handler is still running
        var drainArmed = _time.WatchForTimer(TimeSpan.FromSeconds(30));
        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(30), AbortToken).AsTask();
        await drainArmed.Bounded();
        finishHandler.TrySetResult();
        await shutdown.Bounded();

        // then: listening ended normally once the loops stopped, and the handled message was settled by the handler
        await listening.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await _sqs.Received(1).DeleteMessageAsync(_BusyUrl, "busy-1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_surface_the_failure_of_one_loop_and_stop_the_others()
    {
        // given: a handler that throws while handling inline
        _ReceiveHangingUntilCancelled(_EmptyUrl);
        _ReceiveOnce(_BusyUrl, "busy-1");
        await using var client = _CreateClient(concurrency: 0, _EmptyUrl, _BusyUrl);
        client.OnMessageCallback = (_, _) => throw new InvalidOperationException("handler failed");

        // when
        var act = async () =>
            await client
                .ListeningAsync(TimeSpan.FromSeconds(1), CancellationToken.None)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("handler failed");
    }

    [Fact]
    public async Task should_give_back_messages_a_long_poll_returns_after_the_consumer_paused()
    {
        // given: a long poll is in flight when the consumer pauses, and returns a message only after the pause
        var inFlightPoll = new TaskCompletionSource<ReceiveMessageResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _sqs.ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(request => request.QueueUrl == _BusyUrl),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                _RecordPoll(_BusyUrl);
                return inFlightPoll.Task;
            });
        await using var client = _CreateClient(concurrency: 1, _BusyUrl);
        client.OnMessageCallback = _CommitAndRecord(client);
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await _WaitForPollAsync(_BusyUrl);
        await client.PauseAsync(AbortToken);

        // when
        inFlightPoll.SetResult(new ReceiveMessageResponse { Messages = [_Message("late-1")] });

        // then: the message goes back to the queue at once instead of reaching the handler
        await _WaitForVisibilityResetAsync("late-1");
        _handled.Should().BeEmpty();

        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
    }

    [Fact]
    public async Task should_stop_listening_when_a_cancelled_receive_never_returns()
    {
        // given: a long poll the AWS SDK leaves running after its token is cancelled
        await using var client = _CreateClient(concurrency: 1, _BusyUrl);
        using var stuckPoll = _ReceiveIgnoringCancellation(_BusyUrl);
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await _WaitForPollAsync(_BusyUrl);

        // when
        await cts.CancelAsync();
        var stop = async () => await listening.Bounded();

        // then
        await stop.Should().ThrowAsync<OperationCanceledException>("the caller cancelled, whatever the poll does");
    }

    [Theory]
    [InlineData(0, _BusyUrl)]
    [InlineData(1, _BusyUrl)]
    [InlineData(1, _BusyUrl + ".fifo")]
    public async Task should_give_back_messages_a_receive_returns_after_listening_stopped(
        byte concurrency,
        string queueUrl
    )
    {
        // given: listening stopped while its long poll was still running
        await using var client = _CreateClient(concurrency, queueUrl);
        using var latePoll = _ReceiveIgnoringCancellation(queueUrl);
        client.OnMessageCallback = _CommitAndRecord(client);
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await _WaitForPollAsync(queueUrl);
        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);

        // when: the poll returns a message nobody will handle
        latePoll.Return(_Message("late-1"));

        // then: it goes back to the queue at once instead of staying hidden for its visibility timeout
        await _WaitForVisibilityResetAsync("late-1");
        _handled.Should().BeEmpty();
    }

    [Theory]
    [InlineData(_BusyUrl)]
    [InlineData(_BusyUrl + ".fifo")]
    public async Task should_give_back_messages_a_receive_returns_while_shutdown_drains(string queueUrl)
    {
        // given: shutdown stopped listening, and its drain waits for the long poll that is still running
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        await using var client = _CreateClient(concurrency: 1, queueUrl);
        using var latePoll = _ReceiveIgnoringCancellation(queueUrl);
        client.OnMessageCallback = _CommitAndRecord(client);
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), CancellationToken.None).AsTask();
        await _WaitForPollAsync(queueUrl);
        var drainArmed = _time.WatchForTimer(TimeSpan.FromSeconds(30));
        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(30), AbortToken).AsTask();
        await drainArmed.Bounded();
        await listening.Bounded();

        // when
        latePoll.Return(_Message("late-1"));
        await shutdown.Bounded();

        // then: shutdown gave it back before it disposed the client, and nothing outlived the drain
        await _WaitForVisibilityResetAsync("late-1");
        _handled.Should().BeEmpty();
        _LoggedMessages(4208).Should().BeEmpty();
    }

    [Fact]
    public async Task should_stop_within_the_budget_and_name_the_receive_when_it_never_ends()
    {
        // given: shutdown stopped listening, and the long poll is still running
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        await using var client = _CreateClient(concurrency: 1, _BusyUrl);
        using var stuckPoll = _ReceiveIgnoringCancellation(_BusyUrl);
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), CancellationToken.None).AsTask();
        await _WaitForPollAsync(_BusyUrl);
        var drainArmed = _time.WatchForTimer(TimeSpan.FromMilliseconds(500));
        var shutdown = client.ShutdownAsync(TimeSpan.FromMilliseconds(500), AbortToken).AsTask();
        await drainArmed.Bounded();
        await listening.Bounded();

        // when: the budget runs out
        _time.Advance(TimeSpan.FromMilliseconds(500));
        await shutdown.Bounded();

        // then
        _LoggedMessages(4208)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("0 handlers, 0 receive loops, 1 cancelled receives");
    }

    [Fact]
    public async Task should_stop_within_the_budget_of_a_rebuild_when_a_receive_never_ends()
    {
        // given: listening stopped, and the client waits for the long poll that is still running
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        await using var client = _CreateClient(concurrency: 1, _BusyUrl);
        using var stuckPoll = _ReceiveIgnoringCancellation(_BusyUrl);
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await _WaitForPollAsync(_BusyUrl);
        var lateReceiveArmed = _time.WatchForTimer(TimeSpan.FromSeconds(1));
        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);
        await lateReceiveArmed.Bounded();
        var drainArmed = _time.WatchForTimer(TimeSpan.FromSeconds(2));
        var shutdown = client.ShutdownAsync(TimeSpan.FromSeconds(2), AbortToken).AsTask();
        await drainArmed.Bounded();

        // when: the wait for the receive runs out, before the two seconds the core gives a client it rebuilds
        _time.Advance(TimeSpan.FromSeconds(1));

        // then
        await shutdown.Bounded();
        _LoggedMessages(4212).Should().ContainSingle();
        _LoggedMessages(4208).Should().BeEmpty();
    }

    [Fact]
    public async Task should_log_a_receive_that_fails_after_listening_stopped()
    {
        // given
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        await using var client = _CreateClient(concurrency: 1, _BusyUrl);
        using var latePoll = _ReceiveIgnoringCancellation(_BusyUrl);
        using var cts = new CancellationTokenSource();
        var listening = client.ListeningAsync(TimeSpan.FromSeconds(1), cts.Token).AsTask();
        await _WaitForPollAsync(_BusyUrl);
        await cts.CancelAsync();
        await _IgnoreCancellationAsync(listening);

        // when: the poll fails, and shutdown waits for it
        latePoll.Fail(new AmazonSQSException("connection reset"));
        await client.ShutdownAsync(TimeSpan.FromSeconds(30), AbortToken).AsTask().Bounded();

        // then
        _LoggedMessages(4212).Should().ContainSingle();
    }

    private string[] _LoggedMessages(int eventId)
    {
        return
        [
            .. _logger
                .ReceivedCalls()
                .Select(call => call.GetArguments())
                .Where(arguments => arguments.Length == 5 && arguments[1] is EventId id && id.Id == eventId)
                .Select(arguments => arguments[2]!.ToString()!),
        ];
    }

    private Func<TransportMessage, object?, Task> _CommitAndRecord(AmazonSqsConsumerClient client)
    {
        return async (message, sender) =>
        {
            _handled.Enqueue(message.Id);
            _changed.Release();
            await client.CommitAsync(sender);
        };
    }

    private void _ReceiveHangingUntilCancelled(string queueUrl)
    {
        _sqs.ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(request => request.QueueUrl == queueUrl),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                _RecordPoll(queueUrl);
                return _HangUntilCancelledAsync(call.Arg<CancellationToken>());
            });
    }

    private UncancellablePoll _ReceiveIgnoringCancellation(string queueUrl)
    {
        var poll = new UncancellablePoll();
        _sqs.ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(request => request.QueueUrl == queueUrl),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                _RecordPoll(queueUrl);
                return poll.Response;
            });

        return poll;
    }

    private void _ReceiveEmpty(string queueUrl)
    {
        _sqs.ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(request => request.QueueUrl == queueUrl),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                _RecordPoll(queueUrl);
                return Task.FromResult(new ReceiveMessageResponse { Messages = [] });
            });
    }

    // The first poll returns the messages; later polls hang like an empty long poll would.
    private void _ReceiveOnce(string queueUrl, params string[] receiptHandles)
    {
        var received = 0;
        _sqs.ReceiveMessageAsync(
                Arg.Is<ReceiveMessageRequest>(request => request.QueueUrl == queueUrl),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                _RecordPoll(queueUrl);

                return Interlocked.Increment(ref received) == 1
                    ? Task.FromResult(new ReceiveMessageResponse { Messages = [.. receiptHandles.Select(_Message)] })
                    : _HangUntilCancelledAsync(call.Arg<CancellationToken>());
            });
    }

    private static async Task<ReceiveMessageResponse> _HangUntilCancelledAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return new ReceiveMessageResponse();
    }

    private AmazonSqsConsumerClient _CreateClient(byte concurrency, params string[] queueUrls)
    {
        var options = new AmazonSqsMessagingOptions
        {
            Region = "us-east-1",
            SqsServiceUrl = "http://localhost:4566",
            SnsServiceUrl = "http://localhost:4566",
        };

        var client = new AmazonSqsConsumerClient(
            "orders",
            concurrency,
            Options.Create(options),
            _logger,
            MessageLane.Queue,
            _time
        );
        _SetField(client, "_sqsClient", _sqs);
        _SetField(client, "_queueUrls", ImmutableArray.Create(queueUrls));
        return client;
    }

    private void _RecordPoll(string queueUrl)
    {
        _polls.AddOrUpdate(queueUrl, 1, static (_, count) => count + 1);
        _changed.Release();
    }

    private Task _WaitForHandledAsync(int count)
    {
        return _WaitUntilAsync(() => _handled.Count >= count, "the messages are handled without waiting for a poll");
    }

    private Task _WaitForVisibilityResetAsync(string receiptHandle)
    {
        return _WaitUntilAsync(
            () =>
                _sqs.ReceivedCalls()
                    .Where(call =>
                        string.Equals(
                            call.GetMethodInfo().Name,
                            nameof(IAmazonSQS.ChangeMessageVisibilityBatchAsync),
                            StringComparison.Ordinal
                        )
                    )
                    .SelectMany(call => (List<ChangeMessageVisibilityBatchRequestEntry>)call.GetArguments()[1]!)
                    .Any(entry =>
                        string.Equals(entry.ReceiptHandle, receiptHandle, StringComparison.Ordinal)
                        && entry.VisibilityTimeout == 0
                    ),
            "a paused consumer hands a late-arriving message back to the queue"
        );
    }

    private Task _WaitForPollAsync(string queueUrl)
    {
        return _WaitUntilAsync(() => _polls.GetValueOrDefault(queueUrl) >= 1, $"{queueUrl} is polled");
    }

    private async Task _WaitUntilAsync(Func<bool> condition, string because)
    {
        try
        {
            while (!condition())
            {
                await _changed.WaitAsync(AbortToken).Bounded();
            }
        }
        catch (TimeoutException)
        {
            // Name what never happened instead of the awaited signal.
            condition().Should().BeTrue(because);
            throw;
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

    // The receipt handle doubles as the message id, so a callback can tell the messages apart.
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

    private static void _SetField(AmazonSqsConsumerClient client, string name, object value)
    {
        typeof(AmazonSqsConsumerClient)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
            .SetValue(client, value);
    }

    /// <summary>
    /// A long poll that runs on after its token is cancelled, as the AWS SDK can leave one, until the test ends it.
    /// Declared after the client, so a failed test ends it before the client's disposal waits for it.
    /// </summary>
    private sealed class UncancellablePoll : IDisposable
    {
        private readonly TaskCompletionSource<ReceiveMessageResponse> _response = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        public Task<ReceiveMessageResponse> Response => _response.Task;

        public void Return(params SqsMessage[] messages)
        {
            _response.SetResult(new ReceiveMessageResponse { Messages = [.. messages] });
        }

        public void Fail(Exception exception)
        {
            _response.SetException(exception);
        }

        public void Dispose()
        {
            _response.TrySetCanceled(CancellationToken.None);
        }
    }
}
