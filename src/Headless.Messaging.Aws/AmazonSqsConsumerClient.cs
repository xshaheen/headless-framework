// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Headless.Checks;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Aws;

internal sealed class AmazonSqsConsumerClient(
    string subscriptionName,
    byte concurrency,
    IOptions<AmazonSqsMessagingOptions> options,
    ILogger<AmazonSqsConsumerClient> logger,
    MessageLane lane = MessageLane.Bus,
    TimeProvider? timeProvider = null,
    IServiceProvider? serviceProvider = null,
    bool provisionsTopology = false
) : IConsumerClient
{
    private const string _TransportName = "Amazon SQS";

    // A rejected message reappears after this many seconds, so the core's retry is not delayed by the full timeout.
    private const int _RejectVisibilitySeconds = 3;

    private const string _MessageGroupIdAttribute = "MessageGroupId";

    // Tell the shutdown drain's other work from the handlers, which are tracked without a tag, so its warning can name
    // what outlived it.
    private const string _ReceiveLoopWork = "receive loop";
    private const string _LateReceiveWork = "late receive";

    // The longest visibility timeout SQS accepts: twelve hours.
    private const int _MaxVisibilityTimeoutSeconds = 43_200;

    // Bounds DisposeAsync, which carries no shutdown budget of its own; the core passes its remaining budget to
    // ShutdownAsync instead.
    private static readonly TimeSpan _ShutdownDrainTimeout = TimeSpan.FromSeconds(30);

    // Bounds handing unsettled messages back to the queue, so an unreachable broker cannot hold the host; what it
    // cannot release in time reappears once its visibility runs out.
    private static readonly TimeSpan _ReleaseTimeout = TimeSpan.FromSeconds(5);

    // Bounds waiting for a cancelled receive that may still return messages. The core gives a client it rebuilds two
    // seconds to stop, and the rebuild fails past that, so a receive that never ends must leave time for the close.
    private static readonly TimeSpan _LateReceiveTimeout = TimeSpan.FromSeconds(1);

    private readonly Lock _connectionLock = new();
    private readonly Lock _queueUrlsLock = new();
    private readonly AmazonSqsMessagingOptions _amazonSqsOptions = options.Value;
    private readonly ILogger _logger = logger;
#pragma warning disable CA2213 // False positive: the shutdown budget runs _CloseAsync, which disposes it.
    private readonly SemaphoreSlim _semaphore = new(concurrency);
    private readonly SemaphoreSlim _inlineGate = new(1, 1);
#pragma warning restore CA2213
    private readonly ConsumerPauseGate _pauseGate = new();
    private readonly BrokerReachabilityReporter _reachability = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    private readonly TransportEnvelopeGate _envelopeGate = serviceProvider?.GetService<TransportEnvelopeGate>()
        ?? TransportEnvelopeGate.Strict;

    // Shared by every client of the process, so a runtime subscription creates a topic once rather than once per client
    // and start step.
    private readonly SnsTopicArnCache _topicArns = serviceProvider?.GetService<SnsTopicArnCache>() ?? new();

    private ImmutableArray<string> _queueUrls = [];

    // The running receive loop of each polled queue URL, and the signal that the URL set changed. Both are guarded by
    // _queueUrlsLock together with _queueUrls.
    private readonly Dictionary<string, Task> _receiveLoops = [with(StringComparer.Ordinal)];
    private TaskCompletionSource _queueUrlsChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // The message name each polled queue belongs to, built when the client subscribes: on the Queue lane a queue URL
    // maps to its message, and on the Bus lane the identity queue maps to its message only when it carries one.
    private FrozenDictionary<string, string> _arrivalNames = [];
    private string? _busArrivalName;

    // Every received message the core has not settled yet, keyed by receipt handle: the heartbeat extends their
    // visibility and shutdown releases what is left.
    private readonly ConcurrentDictionary<string, InflightSqsMessage> _unsettled = new(StringComparer.Ordinal);
    private readonly InFlightHandlerTracker _inFlightHandlers = new();
    private readonly ConcurrentDictionary<string, SqsDeleteBatcher> _deleteBatchers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SqsRejectBatcher> _rejectBatchers = new(StringComparer.Ordinal);
#pragma warning disable CA2213 // False positive: the shutdown budget runs _CloseAsync, which disposes it.
    private readonly CancellationTokenSource _stopReceiving = new();
    private readonly CancellationTokenSource _stopHeartbeat = new();
#pragma warning restore CA2213

    // Orders every visibility change of this client: a heartbeat call that read a message as unsettled finishes before a
    // reject or release of that message is sent, so the extension can never land after it and hide the message again.
    // Closing is the exception: it cancels the heartbeat and waits for no call the SDK leaves running. Such a call can
    // still land after the final release and hide a message for one more visibility timeout.
#pragma warning disable CA2213 // False positive: the shutdown budget runs _CloseAsync, which disposes it.
    private readonly SemaphoreSlim _visibilityGate = new(1, 1);
#pragma warning restore CA2213
    private Task? _heartbeat;
    private int _disposed;
    private string _queueUrl = string.Empty;

    private IAmazonSimpleNotificationService? _snsClient;
    private IAmazonSQS? _sqsClient;

    public Func<TransportMessage, object?, Task>? OnMessageCallback { get; set; }

    public Action<LogMessageEventArgs>? OnLogCallback { get; set; }

    public void AttachCallbacks(Func<TransportMessage, object?, Task>? onMessage, Action<LogMessageEventArgs>? onLog)
    {
        OnMessageCallback = onMessage;
        OnLogCallback = onLog;
    }

    public BrokerAddress BrokerAddress => new("aws_sqs", _ResolveBrokerEndpoint());

    private string _ResolveBrokerEndpoint()
    {
        if (!string.IsNullOrWhiteSpace(_queueUrl))
        {
            return _queueUrl;
        }

        var queueUrls = _GetQueueUrlsSnapshot();
        if (queueUrls.Length > 0 && !string.IsNullOrWhiteSpace(queueUrls[0]))
        {
            return queueUrls[0];
        }

        return AwsBrokerEndpoint.Resolve(_amazonSqsOptions.SqsServiceUrl, "sqs", _amazonSqsOptions);
    }

    public async ValueTask<ICollection<string>> FetchMessageNamesAsync(
        IEnumerable<string> messageNames,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(messageNames);

        try
        {
            if (lane == MessageLane.Queue)
            {
                if (
                    !await _ConnectAsync(initSns: false, initSqs: true, cancellationToken: cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    return [];
                }

                var queueUrls = new List<string>();
                foreach (var topic in messageNames)
                {
                    queueUrls.Add(
                        await _ResolveQueueUrlAsync(
                                AwsPhysicalAddress.QueueDestination(_amazonSqsOptions.HostPrefix, topic),
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                    );
                }

                _SetQueueUrls([.. queueUrls]);

                return queueUrls;
            }

            // The Bus lane hands the message names on, so the client that subscribes knows which messages its queue
            // carries; it finds their topic ARNs in the process-wide cache this step fills.
            List<string> names = [.. messageNames];
            _ = _ResolveBusArrivalName(names);

            // A registered subscription's topics, policy, and subscriptions are the deployment's (resources provision),
            // so there is nothing to resolve; only a runtime subscription creates its own.
            if (!provisionsTopology)
            {
                return names;
            }

            var topicArns = await _CreateTopicsAsync(names, cancellationToken).ConfigureAwait(false);
            if (
                !await _ConnectAsync(initSns: false, initSqs: true, cancellationToken: cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                return [];
            }

            await AwsTopology
                .AllowTopicsAsync(_sqsClient!, _queueUrl, topicArns, cancellationToken)
                .ConfigureAwait(false);

            return names;
        }
        catch (AmazonServiceException exception)
        {
            throw _CreateProvisioningFailure("resolve destinations", exception);
        }
    }

    public async ValueTask SubscribeAsync(IEnumerable<string> topics, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(topics);

        try
        {
            if (lane == MessageLane.Queue)
            {
                if (
                    !await _ConnectAsync(initSns: false, initSqs: true, cancellationToken: cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    return;
                }

                ImmutableArray<string> queueUrls = [.. topics];
                Volatile.Write(ref _arrivalNames, _BuildQueueArrivalNames(queueUrls));
                _SetQueueUrls(queueUrls);
                _ready.TrySetResult();
                return;
            }

            List<string> names = [.. topics];
            Volatile.Write(ref _busArrivalName, _ResolveBusArrivalName(names));

            if (!provisionsTopology)
            {
                if (
                    !await _ConnectAsync(initSns: false, initSqs: true, cancellationToken: cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    return;
                }

                _ready.TrySetResult();
                return;
            }

            if (!await _ConnectAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var topicArns = await _CreateTopicsAsync(names, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                await _SubscribeToTopics(topicArns, cancellationToken).ConfigureAwait(false);
            }
            catch (Amazon.SimpleNotificationService.Model.NotFoundException)
            {
                // A topic deleted after this process cached its ARN; forget the names so the supervised retry recreates
                // the topics instead of failing on the stale ARN forever.
                foreach (var name in names)
                {
                    _topicArns.Forget(AwsPhysicalAddress.BusTopic(_amazonSqsOptions.HostPrefix, name));
                }

                throw;
            }

            _ready.TrySetResult();
        }
        catch (AmazonServiceException exception)
        {
            throw _CreateProvisioningFailure("subscribe destinations", exception);
        }
    }

    public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        return new ValueTask(_ready.Task.WaitAsync(cancellationToken));
    }

    public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (
            !await _ConnectAsync(initSns: false, initSqs: true, cancellationToken: cancellationToken)
                .ConfigureAwait(false)
        )
        {
            return;
        }

        if (lane == MessageLane.Bus && _GetQueueUrlsSnapshot().Length == 0)
        {
            _SetQueueUrls([_queueUrl]);
        }

        // Shutdown stops receiving on its own, before it drains, so a caller that never cancels cannot keep feeding a
        // client that is shutting down. The loop is drained with the handlers, so shutdown releases and disposes only
        // after it stopped handing out messages.
        CancellationTokenSource receiveCts;
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Shutdown marks the client disposed under the same lock, so a listen that loses the race returns instead of
        // touching the sources shutdown disposes, and one that wins is registered before shutdown drains.
        lock (_connectionLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            receiveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopReceiving.Token);
            _heartbeat ??= _RunHeartbeatAsync(_stopHeartbeat.Token);
            _inFlightHandlers.Track(listening.Task, _ReceiveLoopWork);
        }

        try
        {
            await _ReceiveLoopAsync(timeout, cancellationToken, receiveCts.Token).ConfigureAwait(false);
        }
        finally
        {
            receiveCts.Dispose();
            listening.TrySetResult();
        }
    }

    // One loop per queue URL, so a long poll on an empty queue never holds back the messages of a busy one. Cancelled
    // through receiveToken by the caller or by shutdown; cancellationToken tells the two apart. A loop that fails
    // stops its siblings and its fault is what listening reports, as one failing receive loop always did.
    private async Task _ReceiveLoopAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken,
        CancellationToken receiveToken
    )
    {
        var loopsCts = CancellationTokenSource.CreateLinkedTokenSource(receiveToken);

        try
        {
            await _SuperviseAsync(timeout, loopsCts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Every loop has ended by now: the supervisor returns only after awaiting them.
            loopsCts.Dispose();
        }
    }

    private async Task _SuperviseAsync(
        TimeSpan timeout,
        CancellationTokenSource loopsCts,
        CancellationToken cancellationToken
    )
    {
        try
        {
            while (true)
            {
                Task urlsChanged;

                // Starting under the lock that guards the URL set and the loops' own exit check means a URL added or
                // re-added while its old loop is finishing still ends up with exactly one loop.
                lock (_queueUrlsLock)
                {
                    foreach (var queueUrl in _queueUrls)
                    {
                        if (!_receiveLoops.ContainsKey(queueUrl))
                        {
                            _receiveLoops[queueUrl] = _RunQueueLoopAsync(
                                queueUrl,
                                timeout,
                                loopsCts,
                                cancellationToken
                            );
                        }
                    }

                    urlsChanged = _queueUrlsChanged.Task;
                }

                await urlsChanged.WaitAsync(loopsCts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (loopsCts.IsCancellationRequested)
        {
            // Stopped by the caller, by shutdown, or by a failed loop; the loops below say which.
        }

        Task[] loops;
        lock (_queueUrlsLock)
        {
            loops = [.. _receiveLoops.Values];
        }

        try
        {
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
        catch
        {
            // A sibling stopped by the failure reports cancellation; the failure itself is what the caller needs.
            var failed = Array.Find(loops, static loop => loop.IsFaulted);
            if (failed is not null)
            {
                ExceptionDispatchInfo.Capture(failed.Exception!.GetBaseException()).Throw();
            }

            throw;
        }
    }

    private async Task _RunQueueLoopAsync(
        string queueUrl,
        TimeSpan timeout,
        CancellationTokenSource loopsCts,
        CancellationToken cancellationToken
    )
    {
        // Yields first: the caller holds the URL lock while it registers this task, and the loop's first step takes it.
        await Task.Yield();

        try
        {
            await _ReceiveQueueLoopAsync(queueUrl, timeout, cancellationToken, loopsCts.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!loopsCts.IsCancellationRequested)
        {
            await loopsCts.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task _ReceiveQueueLoopAsync(
        string queueUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        CancellationToken receiveToken
    )
    {
        var retryDelay = TimeSpan.FromSeconds(1);

        while (true)
        {
            try
            {
                // A URL dropped from the subscription ends its loop; the check and the deregistration are one step, so
                // a URL added again afterwards starts a fresh loop.
                if (!_KeepPolling(queueUrl))
                {
                    return;
                }

                await _pauseGate.WaitIfPausedAsync(receiveToken).ConfigureAwait(false);

                ReceiveMessageResponse response;
                try
                {
                    response = await _ReceiveMessagesAsync(queueUrl, receiveToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (receiveToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (QueueDoesNotExistException ex)
                {
                    // The queue was deleted while the client listened: the same missing topology a connect reports, and
                    // no retry brings it back. Ending listening lets the core mark the subscription failed and rebuild
                    // it, a rebuild that fails the same way until 'resources provision' creates the queue again.
                    throw AwsTopology.Missing($"SQS queue '{_QueueName(queueUrl)}'", ex);
                }
                catch (Exception ex)
                {
                    // The loop retries on its own, so the host hears of a broker outage only through this report.
                    // A refusal SQS answered (4xx such as AccessDenied) proves AWS is reachable, so it never trips
                    // BrokerUnreachable and clears any earlier outage report.
                    _logger.SqsReceiveFailed(ex, subscriptionName);
                    if (AwsBrokerFailures.IsUnreachable(ex))
                    {
                        _reachability.ReportFailure(OnLogCallback, ex);
                    }
                    else if (
                        ex is AmazonServiceException
                        {
                            StatusCode: >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError,
                        }
                    )
                    {
                        _reachability.ReportSuccess(OnLogCallback);
                    }

                    retryDelay = _NextBackoff(retryDelay);
                    await _timeProvider.Delay(retryDelay, receiveToken).ConfigureAwait(false);
                    continue;
                }

                retryDelay = TimeSpan.FromSeconds(1);
                _reachability.ReportSuccess(OnLogCallback);

                if (response.Messages?.Count > 0)
                {
                    await _DispatchAsync(queueUrl, response.Messages, receiveToken).ConfigureAwait(false);
                }
                else
                {
                    await _timeProvider.Delay(timeout, receiveToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
                when (!cancellationToken.IsCancellationRequested && _stopReceiving.IsCancellationRequested)
            {
                // Shutdown stopped the loop; the caller did not cancel, so this is a normal end of listening.
                return;
            }
        }
    }

    private bool _KeepPolling(string queueUrl)
    {
        lock (_queueUrlsLock)
        {
            if (_queueUrls.Contains(queueUrl, StringComparer.Ordinal))
            {
                return true;
            }

            _receiveLoops.Remove(queueUrl);
            return false;
        }
    }

    // Every message of a receive is tracked before the first one is handed over: the ones still waiting for a free
    // handler are already invisible, and the heartbeat must keep them so until their turn comes.
    private async Task _DispatchAsync(
        string queueUrl,
        List<Amazon.SQS.Model.Message> messages,
        CancellationToken cancellationToken
    )
    {
        var isFifo = queueUrl.IsAwsFifoName();
        var received = new InflightSqsMessage[messages.Count];
        for (var i = 0; i < messages.Count; i++)
        {
            received[i] = new InflightSqsMessage(queueUrl, messages[i].ReceiptHandle)
            {
                GroupId = isFifo ? _ReadMessageGroupId(messages[i]) : null,
            };
            _unsettled[received[i].ReceiptHandle] = received[i];
        }

        if (isFifo)
        {
            await _DispatchFifoAsync(messages, received, cancellationToken).ConfigureAwait(false);
            return;
        }

        var dispatched = 0;
        try
        {
            for (; dispatched < messages.Count; dispatched++)
            {
                // A long poll that started before a pause still returns messages, and a pause can land mid-batch: give
                // the rest back so a paused consumer dispatches nothing new, and the loop then waits on the gate.
                if (_pauseGate.IsPaused)
                {
                    await _ReleaseAsync(received[dispatched..]).ConfigureAwait(false);
                    return;
                }

                var sqsMessage = messages[dispatched];
                var inflight = received[dispatched];

                if (concurrency > 0)
                {
                    await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    var handler = Task.Run(
                        async () =>
                        {
                            try
                            {
                                await _ConsumeAsync(inflight, sqsMessage).ConfigureAwait(false);
                            }
                            finally
                            {
                                _ReleaseSemaphore();
                            }
                        },
                        CancellationToken.None // Ensure semaphore release even if cancellation is requested during handler execution
                    );
                    _inFlightHandlers.Track(handler);
                    _ObserveBackgroundHandler(handler);
                }
                else
                {
                    // Without a concurrency bound the client handles one message at a time, across all its queue loops.
                    await _inlineGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var handler = _ConsumeAsync(inflight, sqsMessage);
                        _inFlightHandlers.Track(handler);
                        await handler.ConfigureAwait(false);
                    }
                    finally
                    {
                        _inlineGate.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Never handed to the core: give them back now instead of leaving them hidden for the visibility timeout.
            // When shutdown stopped receiving, they stay tracked for its own release instead: a drain that ends on its
            // budget moves on to that release and disposes the client, so a release this loop starts can land after
            // both and fail, leaving the messages hidden. Still tracked, they are in whatever shutdown releases. An
            // inline handler cancelled mid-message already dropped its own tracking, so this loop still releases that
            // one: shutdown would never see it.
            var release = _stopReceiving.IsCancellationRequested
                ? Array.FindAll(received[dispatched..], message => !_unsettled.ContainsKey(message.ReceiptHandle))
                : received[dispatched..];
            await _ReleaseAsync(release).ConfigureAwait(false);

            throw;
        }
    }

    // A FIFO group keeps its order only if this client hands its messages over one at a time and stops at the first
    // one it does not commit: the rest of the group's batch is hidden for as long as that message, so all of them come
    // back together and SQS hands them out again in sequence order. Different groups carry no order between them and
    // still run side by side when the client has a concurrency bound.
    private async Task _DispatchFifoAsync(
        List<Amazon.SQS.Model.Message> messages,
        InflightSqsMessage[] received,
        CancellationToken cancellationToken
    )
    {
        int[][] groups =
        [
            .. Enumerable
                .Range(0, received.Length)
                .GroupBy(i => received[i].GroupId, StringComparer.Ordinal)
                .Select(static group => group.ToArray()),
        ];

        if (concurrency == 0)
        {
            // Without a concurrency bound the client handles one message at a time, across all its queue loops.
            var current = 0;
            try
            {
                for (; current < groups.Length; current++)
                {
                    var run = _RunFifoGroupAsync(
                        messages,
                        received,
                        groups[current],
                        _inlineGate,
                        slotted: null,
                        cancellationToken
                    );
                    _inFlightHandlers.Track(run);
                    await run.ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // The failed group gave its own rest back; the groups after it were never handed over.
                await _ReleaseAsync([.. groups.Skip(current + 1).SelectMany(group => group).Select(i => received[i])])
                    .ConfigureAwait(false);
                throw;
            }

            return;
        }

        // Returns once every message has a handler slot or went back, as the standard path does, so a receive never
        // takes more messages off the queue than the handlers can take on.
        var slotted = new Task[groups.Length];
        for (var g = 0; g < groups.Length; g++)
        {
            var groupSlotted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            slotted[g] = groupSlotted.Task;
            var group = groups[g];
            var run = Task.Run(
                () => _RunFifoGroupAsync(messages, received, group, _semaphore, groupSlotted, cancellationToken),
                CancellationToken.None // The run gives back what it did not hand over, so it must start even when cancelled.
            );
            _inFlightHandlers.Track(run);
            _ObserveBackgroundHandler(run);
        }

        await Task.WhenAll(slotted).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    // Hands one group's messages over in receive order, each after the previous one settled, and gives back the rest of
    // the group once a message is not committed, the consumer pauses, or receiving stops. The rest is hidden for as long
    // as the message that stopped the group: its reject delay, or a full visibility timeout for one whose handler threw
    // or never settled. Releasing it at once relies on SQS holding a group while one of its messages is in flight, which
    // emulators do not all do; hidden as long, it can never come back ahead of that message.
    //
    // The rest carries that hold on each message, so shutdown's own release, which can run first, gives it back the
    // same way. While a message is handed over and not yet settled, the rest holds for a full visibility timeout: that
    // message may still be in flight for as long.
    private async Task _RunFifoGroupAsync(
        List<Amazon.SQS.Model.Message> messages,
        InflightSqsMessage[] received,
        int[] group,
        SemaphoreSlim gate,
        TaskCompletionSource? slotted,
        CancellationToken cancellationToken
    )
    {
        var visibilitySeconds = (int)_amazonSqsOptions.VisibilityTimeout.TotalSeconds;
        var handedOver = 0;
        try
        {
            while (handedOver < group.Length && !_pauseGate.IsPaused)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                var index = group[handedOver++];
                if (handedOver == group.Length)
                {
                    slotted?.TrySetResult();
                }

                _HoldRest(received, group, handedOver, visibilitySeconds);

                try
                {
                    await _ConsumeAsync(received[index], messages[index]).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }

                if (!received[index].IsCommitted)
                {
                    break;
                }

                _HoldRest(received, group, handedOver, 0);
            }
        }
        finally
        {
            slotted?.TrySetResult();

            var holdSeconds = 0;
            if (handedOver > 0 && received[group[handedOver - 1]] is { IsCommitted: false } blocker)
            {
                holdSeconds = blocker.RejectedForSeconds > 0 ? blocker.RejectedForSeconds : visibilitySeconds;
            }

            _HoldRest(received, group, handedOver, holdSeconds);
            await _ReleaseAsync([.. group[handedOver..].Select(i => received[i])]).ConfigureAwait(false);
        }
    }

    private static void _HoldRest(InflightSqsMessage[] received, int[] group, int handedOver, int holdSeconds)
    {
        for (var i = handedOver; i < group.Length; i++)
        {
            received[group[i]].HoldSeconds = holdSeconds;
        }
    }

    // A FIFO message always carries its group; one read without it shares the strictest order with every other such
    // message of the receive.
    private static string? _ReadMessageGroupId(Amazon.SQS.Model.Message message)
    {
        return message.Attributes?.TryGetValue(_MessageGroupIdAttribute, out var groupId) == true ? groupId : null;
    }

    private async Task _ConsumeAsync(InflightSqsMessage inflight, Amazon.SQS.Model.Message sqsMessage)
    {
        try
        {
            TransportMessage? message;
            try
            {
                message = _CreateTransportMessage(sqsMessage, inflight.QueueUrl);
            }
            catch (JsonException exception)
            {
                _logger.SqsMessageDeserializationFailed(exception);
                await CommitAsync(inflight, CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (InvalidDataException exception)
            {
                _logger.SqsMalformedEnvelope(exception, exception.Message);
                await CommitAsync(inflight, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (message is not { } transportMessage)
            {
                // A builder failure is no verdict on the message: the builder's own lookup may be briefly down. The
                // message goes back to SQS, and the queue's redrive policy bounds how often it is handed out again.
                await RejectAsync(inflight, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            await OnMessageCallback!(transportMessage, inflight).ConfigureAwait(false);
        }
        finally
        {
            // The core settles inside the callback, so a message still tracked here was never settled; the heartbeat
            // must not keep it hidden for good.
            _unsettled.TryRemove(inflight.ReceiptHandle, out _);
        }
    }

    private async Task<ReceiveMessageResponse> _ReceiveMessagesAsync(
        string queueUrl,
        CancellationToken cancellationToken
    )
    {
        var request = new ReceiveMessageRequest(queueUrl)
        {
            WaitTimeSeconds = (int)_amazonSqsOptions.ReceiveWaitTime.TotalSeconds,
            VisibilityTimeout = (int)_amazonSqsOptions.VisibilityTimeout.TotalSeconds,
            MaxNumberOfMessages = SqsDeleteBatcher.MaxBatchSize,
            MessageAttributeNames = ["All"],
            // Completes the send time of a raw message, which carries no Headless headers; a FIFO queue also says
            // which group each message belongs to, so the client can keep each group in order.
            MessageSystemAttributeNames = queueUrl.IsAwsFifoName()
                ? ["SentTimestamp", _MessageGroupIdAttribute]
                : ["SentTimestamp"],
        };
        var receive = _sqsClient!.ReceiveMessageAsync(request, cancellationToken);

        try
        {
            // The token alone does not end the call. Once the response headers have arrived, the SDK reads the body
            // without the token and only disposes the response on cancellation, and a cancellation that lands there
            // can leave the read waiting for bytes that never come.
            return await receive.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Tracked before listening ends, so shutdown's drain waits for it within the budget and the client is
            // still open when the messages of a response that made it after all go back.
            _inFlightHandlers.Track(_GiveBackLateReceiveAsync(queueUrl, receive, cancellationToken), _LateReceiveWork);

            throw;
        }
    }

    // Dispatching under the cancelled token hands nothing over: every message goes back, or stays tracked for shutdown's
    // own release, by the same rules as a batch the stop interrupted.
    private async Task _GiveBackLateReceiveAsync(
        string queueUrl,
        Task<ReceiveMessageResponse> receive,
        CancellationToken cancelledToken
    )
    {
        try
        {
            var response = await receive
                .WaitAsync(_LateReceiveTimeout, _timeProvider, CancellationToken.None)
                .ConfigureAwait(false);

            if (response.Messages is { Count: > 0 } messages)
            {
                await _DispatchAsync(queueUrl, messages, cancelledToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The usual end: the receive was cancelled as asked, or its messages just went back.
        }
        catch (Exception ex)
        {
            // It failed or never ended. Listening is over, so there is nothing to retry; whatever the receive took
            // reappears once its visibility runs out.
            _logger.SqsLateReceiveFailed(ex, subscriptionName);
            receive.Forget();
        }
    }

    private ImmutableArray<string> _GetQueueUrlsSnapshot()
    {
        lock (_queueUrlsLock)
        {
            return _queueUrls;
        }
    }

    private void _SetQueueUrls(ImmutableArray<string> queueUrls)
    {
        TaskCompletionSource changed;

        lock (_queueUrlsLock)
        {
            _queueUrls = queueUrls;
            changed = _queueUrlsChanged;
            _queueUrlsChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        changed.TrySetResult();
    }

    private static TimeSpan _NextBackoff(TimeSpan current)
    {
        return CalculateNextBackoff(current, RandomNumberGenerator.GetInt32(0, 1001));
    }

    internal static TimeSpan CalculateNextBackoff(TimeSpan current, int jitterPermille)
    {
        // Floor at 200ms, ceiling at 30s — jittered exponential backoff for transient SQS errors.
        var floor = TimeSpan.FromMilliseconds(200);
        var ceiling = TimeSpan.FromSeconds(30);
        var doubled = TimeSpan.FromTicks(Math.Max(current.Ticks * 2, floor.Ticks));
        var capped = doubled > ceiling ? ceiling : doubled;
        var jitterWindowTicks = Math.Min(capped.Ticks - floor.Ticks, capped.Ticks / 4);
        var jitterTicks = jitterWindowTicks * Math.Clamp(jitterPermille, 0, 1000) / 1000;
        return capped - TimeSpan.FromTicks(jitterTicks);
    }

    private InvalidOperationException _CreateProvisioningFailure(string stage, AmazonServiceException exception)
    {
        var requiredActions =
            !provisionsTopology ? "sqs:GetQueueUrl, on a queue that 'resources provision' created"
            : lane == MessageLane.Bus
                ? "sns:CreateTopic, sqs:CreateQueue, sqs:GetQueueAttributes, sqs:SetQueueAttributes, sns:Subscribe, sns:SetSubscriptionAttributes"
            : "sqs:CreateQueue";
        var errorCode = string.IsNullOrWhiteSpace(exception.ErrorCode) ? "unknown" : exception.ErrorCode;

        // Only the error code: the AWS exception's message can carry endpoint URLs with credentials or tokens.
        return new InvalidOperationException(
            $"AWS_MESSAGING_PROVISIONING_DENIED: Failed to {stage} for the {lane} lane and subscription '{subscriptionName}' "
                + $"({errorCode}). Verify region/service endpoints and grant the runtime identity only the required actions: "
                + $"{requiredActions}. "
                + (
                    provisionsTopology
                        ? "A runtime subscription creates its own topology and never widens IAM policy automatically."
                        : "The host creates no topology: run 'resources provision' to create the queue, its topics, and their subscriptions."
                )
        );
    }

    private void _ObserveBackgroundHandler(Task task)
    {
        _ = task.ContinueWith(
            completedTask =>
            {
                var exception = completedTask.Exception?.GetBaseException();
                if (exception is not null)
                {
                    _logger.SqsMessageConsumeFailed(exception, subscriptionName);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    public async ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
    {
        var inflight = _GetInflightMessage(sender);

        // Stop extending first: an extension racing the delete would only fail on the deleted message.
        _unsettled.TryRemove(inflight.ReceiptHandle, out _);

        var batcher = _deleteBatchers.GetOrAdd(
            inflight.QueueUrl,
            static (queueUrl, client) => new SqsDeleteBatcher(client._sqsClient!, queueUrl, client._InvalidIdFormatLog),
            this
        );

        await batcher.DeleteAsync(inflight.ReceiptHandle, cancellationToken).ConfigureAwait(false);
        inflight.IsCommitted = true;
    }

    public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
    {
        return _RejectAsync(sender, _RejectVisibilitySeconds, cancellationToken);
    }

    // SQS delays the redelivery itself through the message's visibility timeout, so the delivery is released at once
    // rather than held for the delay.
    public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken)
    {
        var hiddenSeconds = (int)
            Math.Clamp(
                Math.Ceiling(redeliveryDelay.TotalSeconds),
                _RejectVisibilitySeconds,
                _MaxVisibilityTimeoutSeconds
            );

        return _RejectAsync(sender, hiddenSeconds, CancellationToken.None);
    }

    private async ValueTask _RejectAsync(object? sender, int hiddenSeconds, CancellationToken cancellationToken)
    {
        var inflight = _GetInflightMessage(sender);
        inflight.IsCommitted = false;
        inflight.RejectedForSeconds = hiddenSeconds;

        // Stop extending first, or the next heartbeat would hide the rejected message again for a full timeout.
        _unsettled.TryRemove(inflight.ReceiptHandle, out _);

        var batcher = _rejectBatchers.GetOrAdd(
            inflight.QueueUrl,
            static (queueUrl, client) =>
                new SqsRejectBatcher(
                    client._sqsClient!,
                    queueUrl,
                    client._visibilityGate,
                    _RejectVisibilitySeconds,
                    client._MessageNotInflightLog
                ),
            this
        );

        await batcher.RejectAsync(inflight.ReceiptHandle, hiddenSeconds, cancellationToken).ConfigureAwait(false);
    }

    private void _ReleaseSemaphore()
    {
        if (concurrency > 0)
        {
            try
            {
                _semaphore.Release();
            }
            catch (SemaphoreFullException)
            {
                // Defensive: ignore over-release
            }
        }
    }

    public async ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        await _pauseGate.PauseAsync().ConfigureAwait(false);
    }

    public async ValueTask ResumeAsync(CancellationToken cancellationToken = default)
    {
        await _pauseGate.ResumeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        return ShutdownAsync(_ShutdownDrainTimeout);
    }

    public async ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        lock (_connectionLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            _disposed = 1;
        }

        var budget = new TransportShutdownBudget(timeout, _timeProvider);
        _pauseGate.Release();
        _ready.TrySetCanceled(CancellationToken.None);
        await _stopReceiving.CancelAsync().ConfigureAwait(false);

        // Drain in-flight handlers before disposing the SQS client, so a running handler's delete or reject reaches the
        // broker. The heartbeat keeps running meanwhile, so a slow handler's message stays hidden while it finishes.
        // Bounded so a stuck handler cannot hold the host: one still running past the budget has its delete fail and the
        // message is redelivered (at-least-once).
        try
        {
            await _inFlightHandlers.DrainAsync(timeout, _timeProvider).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Disposal must never block or throw.
            var handlers = _CountRunning(tag: null);
            var receiveLoops = _CountRunning(_ReceiveLoopWork);
            var lateReceives = _CountRunning(_LateReceiveWork);

            // With nothing left running, the drain only repeats how the work it waited for ended: a fault that
            // _ObserveBackgroundHandler already logged, or a FIFO group that gave its messages back and was cancelled.
            if (handlers + receiveLoops + lateReceives > 0)
            {
                _logger.SqsShutdownDrainIncomplete(ex, subscriptionName, handlers, receiveLoops, lateReceives);
            }
        }

        // Giving the rest back takes SQS calls, which a slow endpoint can hold longer than the drain left.
        var closed = await budget
            .TryCloseAsync(_CloseAsync, ex => _logger.SqsShutdownCloseFailed(ex, subscriptionName))
            .ConfigureAwait(false);

        // A client that never connected holds nothing at SQS, so its late cleanup is not worth a warning.
        if (!closed && _sqsClient is not null)
        {
            _logger.SqsShutdownCloseIncomplete(subscriptionName);
        }
    }

    private int _CountRunning(object? tag)
    {
        return _inFlightHandlers.Snapshot(tracked => ReferenceEquals(tracked, tag)).Count(task => !task.IsCompleted);
    }

    private async Task _CloseAsync()
    {
        await _stopHeartbeat.CancelAsync().ConfigureAwait(false);
        if (_heartbeat is { } heartbeat)
        {
            await heartbeat.ConfigureAwait(false);
        }

        // Whatever is still unsettled was never handed over or outlived the drain; release it for another consumer now
        // instead of after its visibility timeout, each with its group's hold. A release a FIFO group still runs may
        // have given some of them back meanwhile, so only the ones still unsettled under the gate go.
        await _ReleaseAsync([.. _unsettled.Values], unsettledOnly: true).ConfigureAwait(false);

        _sqsClient?.Dispose();
        _snsClient?.Dispose();
        _stopReceiving.Dispose();
        _stopHeartbeat.Dispose();
        _visibilityGate.Dispose();

        // The two handler gates are left to the garbage collector: a receive loop or a handler that outlived the drain
        // still uses them, and a SemaphoreSlim holds nothing to free until its AvailableWaitHandle is read. A late loop
        // then sees its cancelled token and ends as any stopped one does, instead of failing on a disposed gate.
    }

    // One loop per client extends every unsettled message in batches of ten, instead of a timer per message. Every
    // third of the visibility timeout leaves two chances to extend a message before it would reappear.
    private async Task _RunHeartbeatAsync(CancellationToken cancellationToken)
    {
        var interval = _amazonSqsOptions.VisibilityTimeout / 3;
        var visibilitySeconds = (int)_amazonSqsOptions.VisibilityTimeout.TotalSeconds;

        while (true)
        {
            try
            {
                await _timeProvider.Delay(interval, cancellationToken).ConfigureAwait(false);

                foreach (var queue in _unsettled.Values.GroupBy(static m => m.QueueUrl, StringComparer.Ordinal))
                {
                    foreach (var chunk in queue.Chunk(SqsDeleteBatcher.MaxBatchSize))
                    {
                        await _ExtendAsync(queue.Key, chunk, visibilitySeconds, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The next beat retries; a message reappears only if every beat within its timeout fails.
                _logger.SqsVisibilityHeartbeatFailed(ex, subscriptionName);
            }
        }
    }

    private async Task _ExtendAsync(
        string queueUrl,
        InflightSqsMessage[] chunk,
        int visibilitySeconds,
        CancellationToken cancellationToken
    )
    {
        await _visibilityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Read under the gate: a message settled since the snapshot is left alone, and one settled from here on
            // waits for this call before its own visibility change is sent.
            var unsettled = Array.FindAll(chunk, message => _unsettled.ContainsKey(message.ReceiptHandle));
            if (unsettled.Length == 0)
            {
                return;
            }

            var failures = await _ChangeVisibilityAsync(queueUrl, unsettled, visibilitySeconds, cancellationToken)
                .ConfigureAwait(false);

            foreach (var failed in failures)
            {
                var message = unsettled[int.Parse(failed.Id, CultureInfo.InvariantCulture)];

                // Stops extending a message SQS refused for a reason of the request, such as a receipt handle that is
                // no longer current, which a retry would only refuse again; it may be redelivered. A service-side fault
                // is retried by the next beat. A message settled meanwhile is no longer tracked, so it logs nothing.
                if (failed.SenderFault is true && _unsettled.TryRemove(message.ReceiptHandle, out _))
                {
                    _logger.SqsVisibilityExtensionRefused(subscriptionName, failed.Code, failed.Message);
                }
            }
        }
        finally
        {
            _visibilityGate.Release();
        }
    }

    // Returns the entries SQS refused; each failure's Id is the message's index in messages.
    private async Task<List<Amazon.SQS.Model.BatchResultErrorEntry>> _ChangeVisibilityAsync(
        string queueUrl,
        InflightSqsMessage[] messages,
        int visibilitySeconds,
        CancellationToken cancellationToken
    )
    {
        var entries = new List<ChangeMessageVisibilityBatchRequestEntry>(messages.Length);
        for (var i = 0; i < messages.Length; i++)
        {
            entries.Add(
                new ChangeMessageVisibilityBatchRequestEntry(
                    i.ToString(CultureInfo.InvariantCulture),
                    messages[i].ReceiptHandle
                )
                {
                    VisibilityTimeout = visibilitySeconds,
                }
            );
        }

        // The SDK can leave this call running after its token is cancelled, as it can a receive. Shutdown awaits the
        // heartbeat before it gives messages back, so a call it cannot end must not hold it.
        var change = _sqsClient!.ChangeMessageVisibilityBatchAsync(queueUrl, entries, cancellationToken);
        change.Forget();
        var response = await change.WaitAsync(cancellationToken).ConfigureAwait(false);

        // The SDK leaves an empty result list null.
        return response.Failed ?? [];
    }

    // Each message goes back hidden for its HoldSeconds. Its receipt stays tracked until SQS took the change, and is
    // dropped under the gate right after, so the heartbeat neither loses a message whose release has not happened yet
    // nor hides one again once it is back on the queue. With unsettledOnly, a message something else settled or
    // released meanwhile is left alone.
    private async Task _ReleaseAsync(InflightSqsMessage[] messages, bool unsettledOnly = false)
    {
        if (messages.Length == 0 || _sqsClient is null)
        {
            return;
        }

        using var timeout = new CancellationTokenSource(_ReleaseTimeout, _timeProvider);

        try
        {
            foreach (var batch in messages.GroupBy(static m => (m.QueueUrl, m.HoldSeconds)))
            {
                foreach (var chunk in batch.Chunk(SqsDeleteBatcher.MaxBatchSize))
                {
                    await _visibilityGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                    try
                    {
                        var release = unsettledOnly
                            ? Array.FindAll(chunk, message => _unsettled.ContainsKey(message.ReceiptHandle))
                            : chunk;

                        if (release.Length > 0)
                        {
                            // A refused entry is not retried: its receipt is no longer current, or SQS failed on its
                            // side, and either way it reappears once its visibility runs out.
                            _ = await _ChangeVisibilityAsync(
                                    batch.Key.QueueUrl,
                                    release,
                                    batch.Key.HoldSeconds,
                                    timeout.Token
                                )
                                .ConfigureAwait(false);
                        }

                        foreach (var message in release)
                        {
                            _unsettled.TryRemove(message.ReceiptHandle, out _);
                        }
                    }
                    finally
                    {
                        _visibilityGate.Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.SqsReleaseFailed(ex, subscriptionName, messages.Length);

            // While the client runs, nothing else would release them, and the heartbeat would keep them hidden for good:
            // stop tracking them so they reappear once their visibility runs out. Once receiving stopped, they stay
            // tracked for shutdown's final release, which either has not read them yet or already gave them back.
            if (!_stopReceiving.IsCancellationRequested)
            {
                foreach (var message in messages)
                {
                    _unsettled.TryRemove(message.ReceiptHandle, out _);
                }
            }
        }
    }

    // Asynchronous version of Connect to avoid blocking threads during queue creation. Returns false once shutdown
    // has marked the client disposed, so callers exit cleanly instead of creating leaked AWS SDK clients.
    private async Task<bool> _ConnectAsync(
        bool initSns = true,
        bool initSqs = true,
        CancellationToken cancellationToken = default
    )
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var needsSns = initSns && Volatile.Read(ref _snsClient) is null;
        var needsSqs = initSqs && Volatile.Read(ref _sqsClient) is null;
        var needsBusQueueUrl = initSqs && lane == MessageLane.Bus && string.IsNullOrWhiteSpace(_queueUrl);

        // Fast path if already initialized for requested resources
        if (!needsSns && !needsSqs && !needsBusQueueUrl)
        {
            return true;
        }

        if (needsSns || needsSqs)
        {
            lock (_connectionLock)
            {
                if (_disposed != 0)
                {
                    return false;
                }

                if (needsSns)
                {
                    _snsClient ??= AwsClientFactory.CreateSnsClient(_amazonSqsOptions);
                }

                if (needsSqs)
                {
                    _sqsClient ??= AwsClientFactory.CreateSqsClient(_amazonSqsOptions);
                }
            }
        }

        if (needsBusQueueUrl)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            _queueUrl = await _ResolveQueueUrlAsync(
                    AwsPhysicalAddress.BusSubscriptionQueue(_amazonSqsOptions.HostPrefix, subscriptionName),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        return Volatile.Read(ref _disposed) == 0;
    }

    #region private methods

    // A registered subscription's queue is the deployment's (resources provision), so it is only looked up, and a
    // missing one fails naming that step; a runtime subscription creates its own (CreateQueue is idempotent).
    private Task<string> _ResolveQueueUrlAsync(string queueName, CancellationToken cancellationToken)
    {
        return provisionsTopology
            ? AwsTopology.CreateQueueAsync(_sqsClient!, queueName, cancellationToken)
            : AwsTopology.RequireQueueUrlAsync(_sqsClient!, queueName, cancellationToken);
    }

    // An SQS queue URL ends with the queue's name: https://sqs.{region}.amazonaws.com/{account}/{name}.
    private static string _QueueName(string queueUrl) =>
        queueUrl[(queueUrl.LastIndexOf('/', StringComparison.Ordinal) + 1)..];

    // Both lanes read one envelope: the Queue lane sends the header bag itself, and the Bus lane's SNS subscriptions use
    // raw message delivery, which hands the published body and its one bag attribute to SQS unchanged. A JsonException
    // means the bag is unreadable and an InvalidDataException that the envelope is malformed; both settle terminally. A
    // custom headers builder failure is logged and returns no message, so it is never taken for either.
    private TransportMessage? _CreateTransportMessage(Amazon.SQS.Model.Message sqsMessage, string queueUrl)
    {
        var arrivalName =
            lane == MessageLane.Queue
                ? Volatile.Read(ref _arrivalNames).GetValueOrDefault(queueUrl)
                : Volatile.Read(ref _busArrivalName);

        // A foreign producer on a raw route sends no bag; its message is completed from the queue it arrived on.
        var headers = SqsHeaderCodec.Decode(
            sqsMessage.MessageAttributes,
            allowMissingBag: _envelopeGate.IsRaw(lane, arrivalName)
        );

        if (!_TryApplyCustomHeaders(sqsMessage, headers))
        {
            return null;
        }

        // Stamped after the custom headers builder so neither the wire nor the builder can choose the address.
        headers[Headers.TransportAddress] = queueUrl;

        _envelopeGate.Admit(
            headers,
            new EnvelopeArrival(_TransportName, lane, arrivalName),
            sqsMessage,
            static message => ReadNativeFacts(message)
        );

        var body = sqsMessage.Body;
        return new TransportMessage(headers, body is not null ? Encoding.UTF8.GetBytes(body) : null);
    }

    private bool _TryApplyCustomHeaders(Amazon.SQS.Model.Message sqsMessage, Dictionary<string, string?> headers)
    {
        if (_amazonSqsOptions.CustomHeadersBuilder is not { } builder)
        {
            return true;
        }

        List<KeyValuePair<string, string>> customHeaders;
        try
        {
            var services = serviceProvider
                ?? throw new InvalidOperationException(
                    "The custom headers builder needs a service provider; create the consumer through its factory."
                );
            customHeaders = builder(sqsMessage, services);
        }
        catch (Exception exception)
        {
            // A builder is user code that may throw anything; the caller releases the message for redelivery.
            _logger.SqsCustomHeadersBuilderFailed(exception, subscriptionName);
            return false;
        }

        foreach (var customHeader in customHeaders)
        {
            headers[customHeader.Key] = customHeader.Value;
        }

        return true;
    }

    /// <summary>
    /// Reads the identity of a message that has no Headless message id. SQS assigns <c>MessageId</c> at send and keeps
    /// it on every receive, so a redelivery derives the same id; <c>SentTimestamp</c> is when SQS accepted the message.
    /// </summary>
    internal static NativeEnvelopeFacts ReadNativeFacts(Amazon.SQS.Model.Message message)
    {
        var position = string.IsNullOrWhiteSpace(message.MessageId)
            ? null
            : NativeEnvelopeFacts.Position("sqs", message.MessageId);

        DateTimeOffset? sentAt =
            message.Attributes?.TryGetValue("SentTimestamp", out var sentTimestamp) == true
            && long.TryParse(sentTimestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
                ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
                : null;

        return new NativeEnvelopeFacts(ProducerMessageId: null, position, sentAt);
    }

    // Maps each polled queue to the message it is the queue of, by deriving that queue's name with the function the
    // queue was resolved with. On the Queue lane the subscription name is the message name.
    private FrozenDictionary<string, string> _BuildQueueArrivalNames(ImmutableArray<string> queueUrls)
    {
        var expectedQueueName = AwsPhysicalAddress
            .QueueDestination(_amazonSqsOptions.HostPrefix, subscriptionName)
            .NormalizeForSqsQueueName();
        var arrivalNames = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var queueUrl in queueUrls)
        {
            if (
                Uri.TryCreate(queueUrl, UriKind.Absolute, out var uri)
                && string.Equals(uri.Segments[^1].TrimEnd('/'), expectedQueueName, StringComparison.Ordinal)
            )
            {
                arrivalNames[queueUrl] = subscriptionName;
            }
        }

        return arrivalNames.ToFrozenDictionary(StringComparer.Ordinal);
    }

    // With raw message delivery an SQS message does not say which SNS topic it came from, so a message without Headless
    // headers can be attributed only when the identity's queue carries one message. A raw contract sharing the queue
    // with another message would leave such a message unattributable, so it is refused before anything is consumed.
    private string? _ResolveBusArrivalName(List<string> messageNames)
    {
        var distinct = messageNames.Distinct(StringComparer.Ordinal).ToList();

        if (distinct.Count == 1)
        {
            return distinct[0];
        }

        var raw = distinct.Where(name => _envelopeGate.IsRaw(MessageLane.Bus, name)).ToList();
        if (raw.Count > 0)
        {
            throw new InvalidOperationException(
                $"Bus consumer '{subscriptionName}' consumes raw message {_Quote(raw)} on one SQS queue together with "
                    + $"{_Quote(distinct.Except(raw, StringComparer.Ordinal))}. SNS raw message delivery does not say "
                    + "which topic a message came from, so a message without Headless headers on that queue could not "
                    + "be attributed to its contract. Give each raw message a consumer identity of its own."
            );
        }

        return null;

        static string _Quote(IEnumerable<string> names) => string.Join(", ", names.Select(name => $"'{name}'"));
    }

    private async Task<List<string>> _CreateTopicsAsync(List<string> messageNames, CancellationToken cancellationToken)
    {
        if (
            !await _ConnectAsync(initSns: true, initSqs: false, cancellationToken: cancellationToken)
                .ConfigureAwait(false)
        )
        {
            return [];
        }

        var topicArns = new List<string>(messageNames.Count);
        foreach (var messageName in messageNames)
        {
            var topicArn = await _topicArns
                .GetOrCreateAsync(
                    _snsClient!,
                    AwsPhysicalAddress.BusTopic(_amazonSqsOptions.HostPrefix, messageName),
                    cancellationToken
                )
                .ConfigureAwait(false);

            topicArns.Add(topicArn);
        }

        return topicArns;
    }

    private InflightSqsMessage _GetInflightMessage(object? sender)
    {
        return sender switch
        {
            InflightSqsMessage inflight => inflight,
            string receiptHandle => new InflightSqsMessage(_ResolveFallbackQueueUrl(), receiptHandle),
            _ => throw new InvalidOperationException("SQS commit state is missing the receipt handle."),
        };
    }

    private string _ResolveFallbackQueueUrl()
    {
        if (!string.IsNullOrWhiteSpace(_queueUrl))
        {
            return _queueUrl;
        }

        var queueUrls = _GetQueueUrlsSnapshot();
        return queueUrls.Length == 1 ? queueUrls[0] : _queueUrl;
    }

    private void _InvalidIdFormatLog(string exceptionMessage)
    {
        var logArgs = new LogMessageEventArgs { LogType = MqLogType.InvalidIdFormat, Reason = exceptionMessage };

        OnLogCallback?.Invoke(logArgs);
    }

    private void _MessageNotInflightLog(string exceptionMessage)
    {
        var logArgs = new LogMessageEventArgs { LogType = MqLogType.MessageNotInflight, Reason = exceptionMessage };

        OnLogCallback?.Invoke(logArgs);
    }

    private async Task _SubscribeToTopics(IEnumerable<string> topics, CancellationToken cancellationToken)
    {
        var (queueArn, _) = await AwsTopology
            .GetQueueArnAndPolicyAsync(_sqsClient!, _queueUrl, cancellationToken)
            .ConfigureAwait(false);

        foreach (var topicArn in topics)
        {
            await AwsTopology
                .SubscribeQueueAsync(_snsClient!, topicArn, queueArn, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    #endregion
}

internal sealed record InflightSqsMessage(string QueueUrl, string ReceiptHandle)
{
    private volatile bool _isCommitted;
    private volatile int _rejectedForSeconds;
    private volatile int _holdSeconds;

    /// <summary>The FIFO group the message belongs to; <see langword="null"/> on a standard queue.</summary>
    public string? GroupId { get; init; }

    /// <summary>
    /// Whether the delete of this delivery succeeded and no reject followed it. The core rejects a delivery whose commit
    /// failed, so the last settlement wins.
    /// </summary>
    public bool IsCommitted
    {
        get => _isCommitted;
        set => _isCommitted = value;
    }

    /// <summary>How long the last reject hid the delivery, in seconds; 0 when it was never rejected.</summary>
    public int RejectedForSeconds
    {
        get => _rejectedForSeconds;
        set => _rejectedForSeconds = value;
    }

    /// <summary>
    /// How long, in seconds, the message stays hidden when the client gives it back unhandled: as long as the message
    /// of its FIFO group ahead of it may still be in flight. 0 on a standard queue, or when nothing of its group is.
    /// </summary>
    public int HoldSeconds
    {
        get => _holdSeconds;
        set => _holdSeconds = value;
    }
}

internal static partial class AmazonSqsConsumerClientLog
{
    [LoggerMessage(
        EventId = 4200,
        Level = LogLevel.Error,
        Message = "Failed to deserialize SQS message. The malformed transport envelope was terminally deleted."
    )]
    internal static partial void SqsMessageDeserializationFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 4202,
        Level = LogLevel.Error,
        Message = "Invalid SQS transport envelope: {Reason} The malformed transport envelope was terminally deleted."
    )]
    internal static partial void SqsMalformedEnvelope(this ILogger logger, Exception exception, string reason);

    [LoggerMessage(
        EventId = 4203,
        Level = LogLevel.Error,
        Message = "Error consuming message for subscription {SubscriptionName}"
    )]
    internal static partial void SqsMessageConsumeFailed(
        this ILogger logger,
        Exception exception,
        string subscriptionName
    );

    [LoggerMessage(
        EventId = 4204,
        Level = LogLevel.Warning,
        Message = "Failed to receive SQS messages for subscription {SubscriptionName}; backing off before retry."
    )]
    internal static partial void SqsReceiveFailed(this ILogger logger, Exception exception, string subscriptionName);

    [LoggerMessage(
        EventId = 4205,
        Level = LogLevel.Warning,
        Message = "Failed to extend SQS message visibility for subscription {SubscriptionName}; retrying on the next heartbeat."
    )]
    internal static partial void SqsVisibilityHeartbeatFailed(
        this ILogger logger,
        Exception exception,
        string subscriptionName
    );

    [LoggerMessage(
        EventId = 4206,
        Level = LogLevel.Warning,
        Message = "SQS refused to extend a message's visibility for subscription {SubscriptionName} ({ErrorCode}: {ErrorMessage}); the message may be redelivered while it is still being handled."
    )]
    internal static partial void SqsVisibilityExtensionRefused(
        this ILogger logger,
        string subscriptionName,
        string errorCode,
        string errorMessage
    );

    [LoggerMessage(
        EventId = 4207,
        Level = LogLevel.Warning,
        Message = "Failed to return {MessageCount} unsettled SQS messages to the queue for subscription {SubscriptionName}; they reappear once their visibility timeout runs out."
    )]
    internal static partial void SqsReleaseFailed(
        this ILogger logger,
        Exception exception,
        string subscriptionName,
        int messageCount
    );

    [LoggerMessage(
        EventId = 4208,
        Level = LogLevel.Warning,
        Message = "SQS consumer for subscription {SubscriptionName} stopped with work still running after the shutdown drain: {HandlerCount} handlers, {ReceiveLoopCount} receive loops, {LateReceiveCount} cancelled receives SQS has not ended. Their messages are redelivered."
    )]
    internal static partial void SqsShutdownDrainIncomplete(
        this ILogger logger,
        Exception exception,
        string subscriptionName,
        int handlerCount,
        int receiveLoopCount,
        int lateReceiveCount
    );

    [LoggerMessage(
        EventId = 4210,
        EventName = "SqsShutdownCloseIncomplete",
        Level = LogLevel.Warning,
        Message = "SQS consumer for subscription {SubscriptionName} did not close within the shutdown timeout; it releases its unsettled messages in the background, and any it cannot release reappear once their visibility runs out."
    )]
    internal static partial void SqsShutdownCloseIncomplete(this ILogger logger, string subscriptionName);

    [LoggerMessage(
        EventId = 4211,
        EventName = "SqsShutdownCloseFailed",
        Level = LogLevel.Warning,
        Message = "SQS consumer for subscription {SubscriptionName} failed to close after shutdown stopped waiting for it."
    )]
    internal static partial void SqsShutdownCloseFailed(
        this ILogger logger,
        Exception exception,
        string subscriptionName
    );

    [LoggerMessage(
        EventId = 4212,
        EventName = "SqsLateReceiveFailed",
        Level = LogLevel.Warning,
        Message = "A receive for subscription {SubscriptionName} that was still running when listening stopped failed or did not end in time; any messages it took reappear once their visibility runs out."
    )]
    internal static partial void SqsLateReceiveFailed(
        this ILogger logger,
        Exception exception,
        string subscriptionName
    );

    [LoggerMessage(
        EventId = 4209,
        Level = LogLevel.Warning,
        Message = "The SQS custom headers builder failed for subscription {SubscriptionName}; the message was released for redelivery."
    )]
    internal static partial void SqsCustomHeadersBuilderFailed(
        this ILogger logger,
        Exception exception,
        string subscriptionName
    );
}
