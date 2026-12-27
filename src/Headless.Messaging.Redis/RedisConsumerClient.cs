// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Checks;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Headless.Messaging.Redis;

internal sealed class RedisConsumerClient(
    string subscriptionName,
    byte concurrency,
    IRedisStreamManager redis,
    IOptions<RedisMessagingOptions> options,
    ILogger<RedisConsumerClient> logger,
    MessageLane lane = MessageLane.Queue,
    TimeProvider? timeProvider = null,
    ConsumerSubscriptionKind kind = ConsumerSubscriptionKind.Competing,
    RedisConsumerNameLease? consumerName = null,
    IServiceProvider? serviceProvider = null,
    bool provisionsTopology = false
) : IConsumerClient
{
    private const string _TransportName = "Redis";

    // The longest envelope rejection reason an error context carries; it reaches logs.
    private const int _MaxLoggedReasonLength = 512;

    // A client built without a container still hands a custom headers builder a provider, one with no services.
    private static readonly IServiceProvider _NoServices = new NoServices();

    // Bounds the drain when the client is disposed without a shutdown budget. A handler still running past it keeps
    // its entry pending, so another consumer claims it after PendingClaimMinIdleTime (at-least-once).
    private static readonly TimeSpan _ShutdownDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly string _groupName = RedisPhysicalAddress.ConsumerGroup(lane, subscriptionName);
    private readonly SemaphoreSlim _semaphore = new(concurrency);
    private readonly ConsumerPauseGate _pauseGate = new();
    private readonly BrokerReachabilityReporter _reachability = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly IServiceProvider _serviceProvider = serviceProvider ?? _NoServices;

    private readonly TransportEnvelopeGate _envelopeGate = serviceProvider?.GetService<TransportEnvelopeGate>()
        ?? TransportEnvelopeGate.Strict;

    // Maps each subscribed stream key to the message name it was derived from, so an entry a foreign producer wrote
    // without headers is routed by the stream it arrived on. Keys are escaped names, so a name is never parsed back
    // out of one.
    private FrozenDictionary<string, string> _arrivalNames = [];

    // Tracks the read loops and the handler tasks of the concurrent path so shutdown can drain them before disposing
    // the semaphore.
    private readonly InFlightHandlerTracker _inFlightHandlers = new();

    // Cancelled by shutdown, so the read loops stop on their own when the caller never cancels listening.
    private readonly CancellationTokenSource _stopReading = new();

    // A client built outside the factory competes with nothing in the process, so it reads under the first slot
    // without a lease.
#pragma warning disable CA2213 // False positive: ShutdownAsync disposes it through the shutdown budget.
    private readonly RedisConsumerNameLease _consumerName = consumerName
        ?? RedisConsumerNameLease.Unleased(
            $"{RedisPhysicalAddress.ConsumerGroup(lane, subscriptionName)}:{Environment.MachineName}:0"
        );
#pragma warning restore CA2213

    private int _disposed;
    private string[] _messageNames = null!;

    // Where an every-instance client's group-less reads start: each stream's tail when it subscribed.
    private StreamPosition[] _everyInstanceStart = [];

    // When an every-instance client last read successfully, and whether the gap before its latest read was long enough
    // for the publish-side trim to remove entries it had not read yet.
    private long _lastEveryInstanceRead;
    private int _everyInstanceGap;

    private Func<CancellationToken, Task>? _onReestablished;

    public Func<TransportMessage, object?, Task>? OnMessageCallback { get; set; }

    public Action<LogMessageEventArgs>? OnLogCallback { get; set; }

    public void AttachCallbacks(Func<TransportMessage, object?, Task>? onMessage, Action<LogMessageEventArgs>? onLog)
    {
        OnMessageCallback = onMessage;
        OnLogCallback = onLog;
    }

    public void AttachReestablishedCallback(Func<CancellationToken, Task>? onReestablished)
    {
        _onReestablished = onReestablished;
    }

    public BrokerAddress BrokerAddress => new("redis", options.Value.DisplayEndpoint);

    public async ValueTask SubscribeAsync(
        IEnumerable<string> messageNames,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(messageNames);

        var names = messageNames.ToArray();
        var arr = names
            .Select(messageName => RedisPhysicalAddress.ForLane(options.Value.HostPrefix, lane, messageName))
            .ToArray();
        var arrivalNames = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < names.Length; i++)
        {
            arrivalNames.TryAdd(arr[i], names[i]);
        }

        _arrivalNames = arrivalNames.ToFrozenDictionary(StringComparer.Ordinal);

        if (kind is ConsumerSubscriptionKind.EveryInstance)
        {
            // An every-instance client reads the streams without a consumer group, so it creates nothing on the
            // server and a crashed process leaves nothing behind. Fixing the start at each stream's current tail,
            // rather than reading from "$" later, makes readiness exact: every entry added from here on is read.
            _everyInstanceStart = await redis.GetStreamTailPositionsAsync(arr, cancellationToken).ConfigureAwait(false);
            _messageNames = arr;
            _ready.TrySetResult();
            return;
        }

        // A deployed subscription's groups are the deployment's: resources provision creates them, and the client only
        // reads them. Only a subscription that owns its topology, such as a runtime one, creates its own. Readiness
        // waits for the first group read, so a missing group fails it naming resources provision.
        if (provisionsTopology)
        {
            foreach (var messageName in arr)
            {
                await redis
                    .CreateStreamWithConsumerGroupAsync(messageName, _groupName, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        _messageNames = arr;
    }

    internal Func<Task>? ListeningTrackedHookForTest { get; set; }

    public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        return new ValueTask(_ready.Task.WaitAsync(cancellationToken));
    }

    public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        // The read loops are drained with the handlers, so shutdown disposes the semaphore only after they stopped
        // dispatching: a loop that already passed its shutdown check never waits on a disposed semaphore, and a handler
        // it starts is still waited for.
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inFlightHandlers.TryTrack(listening.Task))
        {
            return;
        }

        try
        {
            if (ListeningTrackedHookForTest is { } onTracked)
            {
                await onTracked().ConfigureAwait(false);
            }

            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            // A lost consumer name stops the reads at once: from then on another client may read under it.
            CancellationTokenSource? readCts = null;
            try
            {
                try
                {
                    readCts = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        _stopReading.Token,
                        _consumerName.Lost
                    );
                }
                catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                // An every-instance client resumes from the last id it read after a lost connection, so it misses nothing
                // the stream still holds. A stream no group reads holds entries only for EveryInstanceStreamMaxAge, so a
                // read gap long enough for the trim to reach unread entries is reported through the re-established callback.
                Volatile.Write(ref _lastEveryInstanceRead, _timeProvider.GetTimestamp());
                var reads =
                    kind is ConsumerSubscriptionKind.EveryInstance
                        ? _ConsumeMessages(
                            _ReportEveryInstanceGapsAsync(
                                redis.PollStreamsFromAsync(
                                    _everyInstanceStart,
                                    timeout,
                                    _ReportEveryInstanceRead,
                                    _pauseGate.WaitIfPausedAsync,
                                    readCts.Token
                                ),
                                readCts.Token
                            ),
                            StreamPosition.NewMessages,
                            readCts.Token
                        )
                        : _ListeningForMessagesAsync(timeout, readCts.Token);

                // Listening lasts as long as the reads. The stream manager retries a failed Redis call on its own, so a
                // read that ends while nobody stopped it can no longer receive: its fault is rethrown (and a read that
                // just ended returns), and the consumer register marks the subscription failed and rebuilds it.
                try
                {
                    await reads.ConfigureAwait(false);
                }
                catch (Exception ex) when (!readCts.IsCancellationRequested)
                {
                    // A read that ended before it ever reached the group, such as on a missing group, fails readiness too.
                    _ready.TrySetException(ex);
                    throw;
                }
                catch (Exception ex) when (readCts.IsCancellationRequested)
                {
                    // Shutdown requested: exit cleanly. A fault a read raised while it stopped is logged, not reported.
                    if (ex is not OperationCanceledException)
                    {
                        logger.RedisReadFailed(ex, _groupName);
                    }
                }
            }
            finally
            {
                readCts?.Dispose();
            }

            // A lost name stops the reads the way shutdown does, but nobody asked listening to stop, so it fails and
            // the consumer register rebuilds the client, which leases a free name.
            if (
                _consumerName.Lost.IsCancellationRequested
                && !cancellationToken.IsCancellationRequested
                && Volatile.Read(ref _disposed) == 0
                && !_stopReading.IsCancellationRequested
            )
            {
                var lost = new InvalidOperationException(
                    $"Redis consumer '{_consumerName.Name}' lost the lease on its name, so it stopped reading group '{_groupName}'."
                );
                _ready.TrySetException(lost);
                throw lost;
            }
        }
        finally
        {
            listening.TrySetResult();
        }
    }

    public async ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
    {
        if (!_TryGetDelivery(sender, out var delivery))
        {
            return;
        }

        await redis.Ack(delivery.Stream, delivery.Group, delivery.Id, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
    {
        // A rejected entry stays pending, unacknowledged, in its place in the stream: the claim pass delivers it again
        // once it has been idle for PendingClaimMinIdleTime. Copying it to the tail would grow the stream and lose its
        // order, and the delay gives an open circuit or a failing store time to recover.
        return ValueTask.CompletedTask;
    }

    // The claim pass already waits PendingClaimMinIdleTime before it delivers a rejected entry again, so the delivery is
    // released at once rather than held for the core's delay as well.
    public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken)
    {
        return RejectAsync(sender, CancellationToken.None);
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var budget = new TransportShutdownBudget(timeout, _timeProvider);
        _pauseGate.Release();
        _ready.TrySetCanceled(CancellationToken.None);
        await _stopReading.CancelAsync().ConfigureAwait(false);

        // Drain in-flight concurrent handlers before disposing the semaphore, so a running handler settles its entry
        // and releases its slot. Bounded so a stuck handler cannot block shutdown; an entry it never settles stays
        // pending and is claimed by another consumer (at-least-once).
        try
        {
            await _inFlightHandlers.DrainAsync(timeout, _timeProvider).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Handler faults are already logged by _ObserveBackgroundHandler; on a drain timeout or fault, log and
            // proceed, because shutdown must never block or throw.
            logger.RedisShutdownDrainIncomplete(ex, _groupName);
        }

        _semaphore.Dispose();
        _stopReading.Dispose();

        if (!_consumerName.IsLeased)
        {
            await _consumerName.DisposeAsync().ConfigureAwait(false);
            return;
        }

        // Released last, so a client created while this one drains cannot read under the same name.
        // An unreachable server answers the release only after its command timeout, and the lease expires on its own.
        var closed = await budget
            .TryCloseAsync(
                () => _consumerName.DisposeAsync().AsTask(),
                ex => logger.RedisShutdownCloseFailed(ex, _groupName)
            )
            .ConfigureAwait(false);

        if (!closed)
        {
            logger.RedisShutdownCloseIncomplete(_groupName);
        }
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
            catch (ObjectDisposedException)
            {
                // A handler that outlived the shutdown drain finishes after the semaphore is gone.
            }
        }
    }

    // The stream manager retries a failed read on its own and the multiplexer reconnects underneath it, so its read
    // loops are the only place the host can learn that Redis went away and came back. A command refusal the server
    // answered (such as NOPERM, WRONGTYPE, or OOM) proves Redis is reachable, so it does not trip BrokerUnreachable
    // and clears an earlier outage report.
    private void _ReportRead(Exception? failure)
    {
        if (failure is null)
        {
            _reachability.ReportSuccess(OnLogCallback);
        }
        else if (RedisBrokerFailures.IsUnreachable(failure))
        {
            _reachability.ReportFailure(OnLogCallback, failure);
        }
        else if (failure is RedisServerException)
        {
            _reachability.ReportSuccess(OnLogCallback);
        }
    }

    // The first group read that reaches the server proves the groups exist, which is when the subscription is ready.
    private void _ReportGroupRead(Exception? failure)
    {
        _ReportRead(failure);

        if (failure is null)
        {
            _ready.TrySetResult();
        }
    }

    private void _ReportEveryInstanceRead(Exception? failure)
    {
        _ReportRead(failure);

        if (failure is not null)
        {
            return;
        }

        var now = _timeProvider.GetTimestamp();
        var previous = Interlocked.Exchange(ref _lastEveryInstanceRead, now);

        // Half the age leaves room for clock skew between the publishers, whose clock sets the trim, and this process.
        if (_timeProvider.GetElapsedTime(previous, now) >= options.Value.EveryInstanceStreamMaxAge / 2)
        {
            Volatile.Write(ref _everyInstanceGap, 1);
        }
    }

    // Raises the signal before the entries read after the gap are dispatched, so a consumer that flushes its state on
    // the signal does not flush what those entries just refreshed.
    private async IAsyncEnumerable<IEnumerable<RedisStreamMessages>> _ReportEveryInstanceGapsAsync(
        IAsyncEnumerable<IEnumerable<RedisStreamMessages>> reads,
        [EnumeratorCancellation] CancellationToken cancellationToken
    )
    {
        await foreach (var set in reads.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (Interlocked.Exchange(ref _everyInstanceGap, 0) != 0 && _onReestablished is { } onReestablished)
            {
                try
                {
                    await onReestablished(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    OnLogCallback?.Invoke(
                        new LogMessageEventArgs
                        {
                            LogType = MqLogType.ExceptionReceived,
                            Reason = $"Reporting a Redis every-instance read gap failed: {ex}",
                        }
                    );
                }
            }

            yield return set;
        }
    }

    private async Task _ListeningForMessagesAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        //first time, we want to read our pending messages, in case we crashed and are recovering.
        var pendingMsgs = redis.PollStreamsPendingMessagesAsync(
            _messageNames,
            _groupName,
            _consumerName.Name,
            timeout,
            _ReportGroupRead,
            cancellationToken
        );

        await _ConsumeMessages(pendingMsgs, StreamPosition.Beginning, cancellationToken).ConfigureAwait(false);

        // Either read ending stops the other, so a subscription never keeps claiming stale entries while it no longer
        // reads new ones, or the reverse.
        using var readsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var stalePendingMsgs = redis.PollStreamsStalePendingMessagesAsync(
            _messageNames,
            _groupName,
            _consumerName.Name,
            options.Value.PendingClaimMinIdleTime,
            timeout,
            _ReportGroupRead,
            _pauseGate.WaitIfPausedAsync,
            readsCts.Token
        );
        var stalePendingReads = _ConsumeMessages(stalePendingMsgs, StreamPosition.Beginning, readsCts.Token);

        //Once we consumed our history, we can start getting new messages.
        var newMsgs = redis.PollStreamsLatestMessagesAsync(
            _messageNames,
            _groupName,
            _consumerName.Name,
            timeout,
            _ReportGroupRead,
            _pauseGate.WaitIfPausedAsync,
            readsCts.Token
        );

        var newReads = _ConsumeMessages(newMsgs, StreamPosition.NewMessages, readsCts.Token);

        var firstEnded = await Task.WhenAny(stalePendingReads, newReads).ConfigureAwait(false);
        await readsCts.CancelAsync().ConfigureAwait(false);

        // Awaited so listening, which the shutdown drain waits for, ends only once neither read can start a handler.
        await Task.WhenAll(stalePendingReads, newReads).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        var otherRead = firstEnded == stalePendingReads ? newReads : stalePendingReads;
        if (otherRead.Exception?.GetBaseException() is { } otherFault and not OperationCanceledException)
        {
            logger.RedisReadFailed(otherFault, _groupName);
        }

        // The read that ended first is why listening ends: its fault, or the caller's cancellation, propagates.
        await firstEnded.ConfigureAwait(false);
    }

    private async Task _ConsumeMessages(
        IAsyncEnumerable<IEnumerable<RedisStreamMessages>> streamsSet,
        RedisValue position,
        CancellationToken cancellationToken
    )
    {
        await foreach (var set in streamsSet.WithCancellation(cancellationToken))
        {
            foreach (var stream in set)
            {
                if (stream.Exhausted is { Length: > 0 } exhausted)
                {
                    await _pauseGate.WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);

                    // Left pending when shutdown interrupts, so the next claim finds the entry past its budget again.
                    if (_stopReading.IsCancellationRequested)
                    {
                        return;
                    }

                    await _GiveUpOnExhaustedAsync(stream.Key.ToString(), exhausted).ConfigureAwait(false);
                }

                foreach (var entry in stream.Entries)
                {
                    await _pauseGate.WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);
                    if (entry.IsNull)
                    {
                        continue;
                    }

                    // CancelAsync marks the stop at once but cancels the linked read token from a later callback, so
                    // a batch read before shutdown could still reach the handler. The entry stays pending in the
                    // group, and the claim pass of another consumer delivers it.
                    if (_stopReading.IsCancellationRequested)
                    {
                        return;
                    }

                    if (concurrency > 0)
                    {
                        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                        var handlerTask = Task.Run(
                            async () =>
                            {
                                try
                                {
                                    await consumeAsync(position, stream, entry).ConfigureAwait(false);
                                }
                                finally
                                {
                                    _ReleaseSemaphore();
                                }
                            },
                            CancellationToken.None // Ensure semaphore release even if cancellation is requested during handler execution
                        );

                        _inFlightHandlers.Track(handlerTask);
                        _ObserveBackgroundHandler(handlerTask);
                    }
                    else
                    {
                        await consumeAsync(position, stream, entry).ConfigureAwait(false);
                    }
                }
            }
        }

        async Task consumeAsync(RedisValue position, RedisStreamMessages stream, StreamEntry entry)
        {
            try
            {
                TransportMessage? message;
                string? builderFailure;
                try
                {
                    message = _CreateMessage(stream.Key.ToString(), entry, out builderFailure);
                }
                catch (Exception ex)
                {
                    var errorContext = _CreateMalformedEntryErrorContext(ex, entry);
                    logger.InvalidRedisEntry(errorContext.Exception, entry.Id, stream.Key, position, _groupName);

                    try
                    {
                        await _ReportConsumeErrorAsync(errorContext).ConfigureAwait(false);
                    }
                    finally
                    {
                        // A group-less read keeps no pending entry, so there is nothing to acknowledge.
                        if (kind is ConsumerSubscriptionKind.Competing)
                        {
                            try
                            {
                                await redis
                                    .Ack(stream.Key.ToString(), _groupName, entry.Id.ToString(), CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception ackEx) when (ackEx is not OperationCanceledException)
                            {
                                // Leave the entry pending for the claim pass instead of killing a sequential read loop
                                // on a transient Redis error.
                                logger.RedisMalformedEntryAckFailed(
                                    ackEx,
                                    stream.Key.ToString(),
                                    _groupName,
                                    entry.Id.ToString()
                                );
                            }
                        }
                    }

                    return;
                }

                if (message is not { } transportMessage)
                {
                    // A builder failure is no verdict on the entry: the builder's own lookup may be briefly down. The
                    // entry stays pending, unacknowledged, and the claim pass hands it out again; a group-less read
                    // keeps no pending entry, so its delivery is dropped. The builder's message can quote the entry,
                    // so only its type name reaches the callback.
                    await _ReportConsumeErrorAsync(
                            new RedisMessagingOptions.ConsumeErrorContext(
                                new InvalidOperationException(
                                    $"The custom headers builder failed for Redis entry [{entry.Id}]: {builderFailure}."
                                ),
                                new StreamEntry(entry.Id, [])
                            )
                        )
                        .ConfigureAwait(false);
                    return;
                }

                object delivery =
                    kind is ConsumerSubscriptionKind.EveryInstance
                        ? new RedisEveryInstanceDelivery(stream.Key.ToString(), entry.Id.ToString())
                        : new RedisConsumerDelivery(stream.Key.ToString(), _groupName, entry.Id.ToString());

                await OnMessageCallback!(transportMessage, delivery).ConfigureAwait(false);
            }
            finally
            {
                var positionName =
                    position == StreamPosition.Beginning
                        ? nameof(StreamPosition.Beginning)
                        : nameof(StreamPosition.NewMessages);
                logger.RedisEntryDelivered(entry.Id, positionName);
            }
        }
    }

    // Acknowledging is how Redis stops handing the entry out; the entry itself stays in the stream, readable with XRANGE,
    // until StreamMaxAge trims it. Only the id is reported, as for a malformed entry.
    private async Task _GiveUpOnExhaustedAsync(string streamKey, RedisExhaustedEntry[] exhausted)
    {
        foreach (var entry in exhausted)
        {
            var entryId = entry.Id.ToString();

            try
            {
                await redis.Ack(streamKey, _groupName, entryId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The entry stays pending, so the next claim finds it past its budget and gives up on it again; a
                // broker that is down fails the next read, which is what reports it unreachable.
                logger.RedisDeliveryBudgetAckFailed(ex, streamKey, _groupName, entryId);
                continue;
            }

            logger.RedisDeliveryBudgetExhausted(
                streamKey,
                _groupName,
                entryId,
                entry.DeliveryCount,
                options.Value.MaxDeliveryCount
            );

            await _ReportConsumeErrorAsync(
                    new RedisMessagingOptions.ConsumeErrorContext(
                        new InvalidOperationException(
                            $"Redis entry [{entryId}] on stream '{streamKey}' of group '{_groupName}' was delivered {entry.DeliveryCount.ToString(CultureInfo.InvariantCulture)} times, past MaxDeliveryCount, and was acknowledged without being handled; XRANGE still reads it until StreamMaxAge trims it."
                        ),
                        new StreamEntry(entry.Id, [])
                    )
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>The message name whose stream is <paramref name="streamKey"/>, when this client subscribed it.</summary>
    internal string? ArrivalName(string streamKey) => _arrivalNames.GetValueOrDefault(streamKey);

    /// <summary>
    /// Identifies an entry by its stream and id. Redis has no producer message id field, and an entry id is fixed for
    /// the entry's life, so a redelivery from the pending list carries the same identity.
    /// </summary>
    internal static NativeEnvelopeFacts NativeFacts(string streamKey, string entryId) =>
        new(
            ProducerMessageId: null,
            PositionId: NativeEnvelopeFacts.Position("redis", streamKey, entryId),
            StoredAt: RedisMessage.StoredAt(entryId)
        );

    /// <summary>
    /// Builds the transport message of <paramref name="entry"/>: reads its fields, applies the custom headers builder,
    /// stamps the address, then completes and checks the envelope. A thrown failure means the entry is malformed. A
    /// custom headers builder failure is logged instead and returns no message, with the failure's type name in
    /// <paramref name="builderFailure"/>.
    /// </summary>
    private TransportMessage? _CreateMessage(string streamKey, StreamEntry entry, out string? builderFailure)
    {
        var arrivalName = ArrivalName(streamKey);
        var message = RedisMessage.Create(entry, headersOptional: _envelopeGate.IsRaw(lane, arrivalName));

        builderFailure = null;
        if (options.Value.CustomHeadersBuilder is { } customHeadersBuilder)
        {
            try
            {
                var customHeaders = customHeadersBuilder(entry, _serviceProvider);

                foreach (var customHeader in customHeaders)
                {
                    message.Headers[customHeader.Key] = customHeader.Value;
                }
            }
            catch (Exception ex)
            {
                // A builder is user code that may throw anything (or return null/invalid keys); the caller leaves the
                // entry pending for redelivery.
                logger.RedisCustomHeadersBuilderFailed(ex, entry.Id, streamKey, _groupName);
                builderFailure = ex.GetType().Name;
                return null;
            }
        }

        // Stamped after the custom headers builder so neither the wire nor the builder can choose the address.
        message.Headers[Headers.TransportAddress] = streamKey;

        var entryId = entry.Id.ToString();
        try
        {
            _envelopeGate.Admit(
                message.Headers,
                new EnvelopeArrival(_TransportName, lane, arrivalName),
                (StreamKey: streamKey, EntryId: entryId),
                static position => NativeFacts(position.StreamKey, position.EntryId)
            );
        }
        catch (InvalidDataException ex)
        {
            throw RedisMessage.InvalidHeaders(entryId, ex);
        }

        return message;
    }

    private static RedisMessagingOptions.ConsumeErrorContext _CreateMalformedEntryErrorContext(
        Exception exception,
        StreamEntry entry
    )
    {
        var entryId = entry.Id.ToString();
        Exception safeException = exception switch
        {
            // Only the envelope gate wraps an InvalidDataException. Its reason tells a missing id from a conflicting
            // name or an over-long id, and quotes no header value except a sanitized, bounded message name, so it is
            // kept; it is sanitized again here because it reaches logs. A JSON parse failure keeps the generic text
            // because the serializer's message can quote the raw headers field.
            MessageDeserializationException { InnerException: InvalidDataException rejection } =>
                RedisMessage.InvalidHeaders(
                    entryId,
                    new InvalidDataException(LogSanitizer.Sanitize(rejection.Message, _MaxLoggedReasonLength))
                ),
            MessageDeserializationException { InnerException: not null } => RedisMessage.InvalidHeaders(
                entryId,
                new InvalidDataException("The Redis message headers could not be parsed.")
            ),
            // A missing headers or body field: the message names only the entry id.
            MessageDeserializationException => exception,
            _ => new InvalidDataException($"Redis entry [{entryId}] contains a malformed Messaging envelope."),
        };

        return new RedisMessagingOptions.ConsumeErrorContext(safeException, new StreamEntry(entry.Id, []));
    }

    private async Task _ReportConsumeErrorAsync(RedisMessagingOptions.ConsumeErrorContext errorContext)
    {
        try
        {
            var onError = options.Value.OnConsumeError?.Invoke(errorContext);

            await (onError ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (Exception onError)
        {
            logger.RedisConsumeErrorCallbackFailed(onError, nameof(RedisMessagingOptions.OnConsumeError));
        }
        finally
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.RedisConsumeError,
                    Reason = errorContext.Exception.Message,
                }
            );
        }
    }

    private void _ObserveBackgroundHandler(Task task)
    {
        _ = task.ContinueWith(
            completedTask =>
            {
                var exception = completedTask.Exception?.GetBaseException();
                if (exception is not null)
                {
                    logger.RedisBackgroundHandlerFailed(exception, _groupName);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    private static bool _TryGetDelivery(object? sender, out RedisConsumerDelivery delivery)
    {
        switch (sender)
        {
            case RedisConsumerDelivery redisDelivery:
                delivery = redisDelivery;
                return true;

            case (string stream, string group, string id):
                delivery = new RedisConsumerDelivery(stream, group, id);
                return true;

            default:
                delivery = default;
                return false;
        }
    }
}

/// <summary>A service provider with no services, for a client built without a container.</summary>
file sealed class NoServices : IServiceProvider
{
    public object? GetService(Type serviceType) => null;
}

internal readonly record struct RedisConsumerDelivery(string Stream, string Group, string Id);

/// <summary>
/// The settlement token of a group-less read. CommitAsync and RejectAsync ignore it: the read left no pending entry to
/// acknowledge, and an every-instance delivery is never redelivered.
/// </summary>
internal readonly record struct RedisEveryInstanceDelivery(string Stream, string Id);

internal static partial class RedisConsumerClientLog
{
    [LoggerMessage(
        EventId = 3004,
        Level = LogLevel.Error,
        Message = "Redis entry {EntryId} on stream {StreamKey} at position {Position} of group {GroupId} is not valid for Messaging, see inner exception for more details."
    )]
    internal static partial void InvalidRedisEntry(
        this ILogger logger,
        Exception exception,
        RedisValue entryId,
        RedisKey streamKey,
        RedisValue position,
        string groupId
    );

    [LoggerMessage(
        EventId = 3005,
        Level = LogLevel.Error,
        Message = "Unhandled exception occurred in {Action} action, Exception has been caught"
    )]
    internal static partial void RedisConsumeErrorCallbackFailed(
        this ILogger logger,
        Exception exception,
        string action
    );

    [LoggerMessage(
        EventId = 3006,
        Level = LogLevel.Debug,
        Message = "Redis stream entry [{EntryId}] [position : {PositionName}] was delivered"
    )]
    internal static partial void RedisEntryDelivered(this ILogger logger, RedisValue entryId, string positionName);

    [LoggerMessage(
        EventId = 3007,
        Level = LogLevel.Error,
        Message = "Unhandled exception in Redis background message handler for group {GroupId}"
    )]
    internal static partial void RedisBackgroundHandlerFailed(this ILogger logger, Exception exception, string groupId);

    [LoggerMessage(
        EventId = 3008,
        Level = LogLevel.Warning,
        Message = "Redis consumer of group {GroupId} shut down before its in-flight handlers finished; their unsettled entries stay pending for another consumer to claim"
    )]
    internal static partial void RedisShutdownDrainIncomplete(this ILogger logger, Exception exception, string groupId);

    [LoggerMessage(
        EventId = 3025,
        EventName = "RedisShutdownCloseIncomplete",
        Level = LogLevel.Warning,
        Message = "Redis did not release the consumer name of group {GroupId} within the shutdown timeout; the release continues in the background, and otherwise the name expires on its own"
    )]
    internal static partial void RedisShutdownCloseIncomplete(this ILogger logger, string groupId);

    [LoggerMessage(
        EventId = 3026,
        EventName = "RedisShutdownCloseFailed",
        Level = LogLevel.Warning,
        Message = "Redis consumer of group {GroupId} failed to close after shutdown stopped waiting for it"
    )]
    internal static partial void RedisShutdownCloseFailed(this ILogger logger, Exception exception, string groupId);

    [LoggerMessage(
        EventId = 3009,
        Level = LogLevel.Warning,
        Message = "The custom headers builder failed for Redis entry {EntryId} on stream {StreamKey} of group {GroupId}; the entry is left unacknowledged, so the group hands it out again"
    )]
    internal static partial void RedisCustomHeadersBuilderFailed(
        this ILogger logger,
        Exception exception,
        RedisValue entryId,
        RedisKey streamKey,
        string groupId
    );

    [LoggerMessage(
        EventId = 3023,
        EventName = "RedisDeliveryBudgetExhausted",
        Level = LogLevel.Warning,
        Message = "Redis entry {EntryId} on stream {StreamKey} of group {GroupId} was delivered {DeliveryCount} times, past MaxDeliveryCount {MaxDeliveryCount}; it was acknowledged without being handled and stays readable with XRANGE until StreamMaxAge trims it"
    )]
    internal static partial void RedisDeliveryBudgetExhausted(
        this ILogger logger,
        string streamKey,
        string groupId,
        string entryId,
        int deliveryCount,
        int? maxDeliveryCount
    );

    [LoggerMessage(
        EventId = 3024,
        EventName = "RedisDeliveryBudgetAckFailed",
        Level = LogLevel.Warning,
        Message = "Redis entry {EntryId} on stream {StreamKey} of group {GroupId} is past MaxDeliveryCount, but acknowledging it failed; it stays pending and the next claim gives up on it again"
    )]
    internal static partial void RedisDeliveryBudgetAckFailed(
        this ILogger logger,
        Exception exception,
        string streamKey,
        string groupId,
        string entryId
    );

    [LoggerMessage(
        EventId = 3019,
        Level = LogLevel.Error,
        Message = "A Redis stream read of group {GroupId} failed after listening had already begun to stop"
    )]
    internal static partial void RedisReadFailed(this ILogger logger, Exception exception, string groupId);

    [LoggerMessage(
        EventId = 3031,
        EventName = "RedisMalformedEntryAckFailed",
        Level = LogLevel.Warning,
        Message = "Acknowledging malformed Redis entry {EntryId} on stream {StreamKey} of group {GroupId} failed; it stays pending for the claim pass"
    )]
    internal static partial void RedisMalformedEntryAckFailed(
        this ILogger logger,
        Exception exception,
        string streamKey,
        string groupId,
        string entryId
    );
}
