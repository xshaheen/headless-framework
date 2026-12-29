// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.Channels;
using Headless.Checks;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;

namespace Headless.Messaging.InMemory;

/// <summary>
/// Consumer client for in-memory message queue.
/// </summary>
internal sealed class InMemoryConsumerClient : IConsumerClient
{
    // Bounds pending-message memory when a consumer is paused or slower than the publisher.
    // Publishers call AddSubscribeMessage under MemoryQueue's global lock, so overflow must
    // drop (TryAdd) rather than block — a blocking Add would stall every publisher.
    private const int _MaxPendingMessages = 65_536;

    private static readonly TimeSpan _ShutdownDrainTimeout = TimeSpan.FromSeconds(30);

    private readonly MemoryQueue _queue;
    private readonly string _groupId;
    private readonly MessageLane _lane;
    private readonly byte _groupConcurrent;

    // Bounded with the default Wait mode so TryWrite reports a full queue; DropWrite would discard silently.
    private readonly Channel<Delivery> _messageQueue = Channel.CreateBounded<Delivery>(
        new BoundedChannelOptions(_MaxPendingMessages) { FullMode = BoundedChannelFullMode.Wait }
    );

    // A redelivery delay and the shutdown drain wait real time, as a broker's would; a test passes a clock to step
    // through them.
    private readonly TimeProvider _redeliveryClock;

    // Cancels the redelivery delays still pending when the client is disposed, so their timers do not outlive it.
    private readonly CancellationTokenSource _disposeCts = new();

    private readonly SemaphoreSlim _semaphore;
    private readonly InFlightHandlerTracker _inFlightHandlers = new();
    private readonly ConsumerPauseGate _pauseGate = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    // Bumped by every drain, so a rejected message whose delay was pending when the queue was drained is dropped too,
    // and by DropPendingRedeliveries, which drops only those.
    private int _drainGeneration;

    // The delivery the listening loop has read and holds at the pause gate or while it waits for a free slot, before
    // its callback starts.
    private Delivery? _deliveryAwaitingStart;

    // Holds the listening loop between starting a concurrent handler and tracking it.
    internal Func<Task>? HandlerStartedHookForTest { get; set; }

    /// <summary>
    /// Initializes a new instance of the InMemoryConsumerClient class.
    /// </summary>
    /// <param name="queue">The in-memory queue instance</param>
    /// <param name="groupId">The consumer group ID</param>
    /// <param name="groupConcurrent">The concurrency level for the group</param>
    /// <param name="lane">The lane the group consumes</param>
    /// <param name="redeliveryClock">
    /// The clock a rejected message's redelivery delay runs on; <see cref="TimeProvider.System"/> when omitted.
    /// </param>
    public InMemoryConsumerClient(
        MemoryQueue queue,
        string groupId,
        byte groupConcurrent,
        MessageLane lane = MessageLane.Bus,
        TimeProvider? redeliveryClock = null
    )
    {
        _redeliveryClock = redeliveryClock ?? TimeProvider.System;
        _queue = queue;
        _groupId = groupId;
        _lane = lane;
        _groupConcurrent = groupConcurrent;
        _semaphore = new SemaphoreSlim(groupConcurrent);
        _queue.RegisterConsumerClient(lane, groupId, this);
    }

    /// <summary>
    /// Gets or sets the callback function to handle received messages.
    /// </summary>
    public Func<TransportMessage, object?, Task>? OnMessageCallback { get; set; }

    /// <summary>
    /// Gets or sets the callback function for logging events.
    /// </summary>
    public Action<LogMessageEventArgs>? OnLogCallback { get; set; }

    public void AttachCallbacks(Func<TransportMessage, object?, Task>? onMessage, Action<LogMessageEventArgs>? onLog)
    {
        OnMessageCallback = onMessage;
        OnLogCallback = onLog;
    }

    /// <summary>
    /// Gets the broker address information.
    /// </summary>
    public BrokerAddress BrokerAddress => new("in_memory", "localhost");

    /// <summary>
    /// Subscribes to the specified message names.
    /// </summary>
    /// <param name="messageNames">The list of message names to subscribe to</param>
    /// <returns>A completed task</returns>
    /// <exception cref="ArgumentNullException">Thrown when messageNames is null</exception>
    public ValueTask SubscribeAsync(IEnumerable<string> messageNames, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(messageNames);
        cancellationToken.ThrowIfCancellationRequested();
        _queue.Subscribe(_lane, _groupId, messageNames);
        _ready.TrySetResult();

        return ValueTask.CompletedTask;
    }

    public ValueTask WaitUntilReadyAsync(CancellationToken cancellationToken = default)
    {
        return new ValueTask(_ready.Task.WaitAsync(cancellationToken));
    }

    /// <summary>Whether the client is paused, as an open circuit pauses it, so it starts no message until it resumes.</summary>
    internal bool IsPaused => _pauseGate.IsPaused;

    /// <summary>
    /// Drains all pending messages from the internal queue without processing them, the one the listening loop holds
    /// at the pause gate or while it waits for a free slot included.
    /// </summary>
    public void DrainPendingMessages()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _drainGeneration);
        _DropPendingDeliveries();
        Volatile.Read(ref _deliveryAwaitingStart)?.Drop();
    }

    /// <summary>
    /// Drops every rejected message whose redelivery delay is still pending, and leaves the queued deliveries for the
    /// listening loop.
    /// </summary>
    internal void DropPendingRedeliveries() => Interlocked.Increment(ref _drainGeneration);

    private void _DropPendingDeliveries()
    {
        while (_messageQueue.Reader.TryRead(out var delivery))
        {
            delivery.TakeIn();
        }
    }

    /// <summary>
    /// Writes <paramref name="delivery"/> for the listening loop, counted on the queue as outstanding until a consumer
    /// takes it in, so a reader of the queue's counts knows a message is in flight before it has a received row.
    /// </summary>
    private bool _TryHandOver(Delivery delivery)
    {
        _queue.DeliveryOutstanding();
        if (_messageQueue.Writer.TryWrite(delivery))
        {
            _queue.DeliveryHandedOver();
            return true;
        }

        delivery.TakeIn();
        return false;
    }

    /// <summary>
    /// Adds a message to the message queue for processing. When the pending queue is full the
    /// message is dropped and reported through <see cref="OnLogCallback"/>.
    /// </summary>
    /// <param name="message">The transport message to add</param>
    public void AddSubscribeMessage(TransportMessage message)
    {
        if (!_TryHandOver(new Delivery(message, deliveryCount: 1, _queue)))
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason =
                        $"Pending message queue for group '{_groupId}' is full ({_MaxPendingMessages}); message '{message.Name}' dropped.",
                }
            );
        }
    }

    /// <summary>
    /// Listens for messages with the specified timeout.
    /// </summary>
    /// <param name="timeout">Unused; the loop awaits the next message and wakes on arrival or cancellation, so it never polls.</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>A task representing the listening operation</returns>
    public async ValueTask ListeningAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        // The loop is drained with the handlers, so shutdown disposes the semaphore only after the loop stopped
        // dispatching: a delivery it already took past its shutdown check still gets its handler tracked and waited for.
        var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inFlightHandlers.TryTrack(listening.Task))
        {
            return;
        }

        try
        {
            await _ConsumeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            listening.TrySetResult();
        }
    }

    private async Task _ConsumeAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            Delivery delivery;
            try
            {
                delivery = await _messageQueue.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (ChannelClosedException)
            {
                // Disposal completes the channel: nothing more will arrive.
                break;
            }

            // Taken in here once the delivery leaves this loop, unless a concurrent handler owns it by then: a
            // callback that returns without settling, or a stop while the delivery waits, would otherwise count it
            // outstanding for good.
            var handlerOwnsDelivery = false;
            try
            {
                // Published while it waits, so a drain or shutdown drops it with the messages queued behind it: on a
                // paused client, or behind a handler that holds the last free slot, it is no further along than they are.
                Volatile.Write(ref _deliveryAwaitingStart, delivery);
                await _pauseGate.WaitIfPausedAsync(cancellationToken).ConfigureAwait(false);

                if (Volatile.Read(ref _disposed) != 0)
                {
                    Volatile.Write(ref _deliveryAwaitingStart, null);
                    break;
                }

                if (_groupConcurrent > 0)
                {
                    try
                    {
                        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
                    {
                        Volatile.Write(ref _deliveryAwaitingStart, null);
                        // Shut down while waiting for a slot: the delivery goes with the client.
                        break;
                    }
                }

                Volatile.Write(ref _deliveryAwaitingStart, null);

                if (Volatile.Read(ref _disposed) != 0 || !delivery.TryStart())
                {
                    // A drain or shutdown dropped it while it waited; the slot it took goes back for the next delivery.
                    _ReleaseSemaphore();
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        break;
                    }

                    continue;
                }

                if (_groupConcurrent > 0)
                {
                    var handler = Task.Run(
                        async () =>
                        {
                            try
                            {
                                // The delivery is the settlement token: a reject requeues it from there.
                                await (
                                    OnMessageCallback?.Invoke(delivery.Message, delivery) ?? Task.CompletedTask
                                ).ConfigureAwait(false);
                            }
                            finally
                            {
                                delivery.TakeIn();
                                _ReleaseSemaphore();
                            }
                        },
                        CancellationToken.None // Ensure semaphore release even if cancellation is requested during handler execution
                    );
                    handlerOwnsDelivery = true;

                    if (HandlerStartedHookForTest is { } handlerStarted)
                    {
                        await handlerStarted().ConfigureAwait(false);
                    }

                    // Tracked so shutdown waits for the handler before it disposes the semaphore the handler releases.
                    _inFlightHandlers.Track(handler);
                    _ObserveBackgroundFault(handler, delivery);
                }
                else
                {
                    if (OnMessageCallback is not null)
                    {
                        try
                        {
                            await OnMessageCallback.Invoke(delivery.Message, delivery).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Mirror the concurrent branch: keep consuming, so a single bad message does not poison the
                            // in-memory listener loop.
                            _ReleaseFaultedDelivery(delivery, ex, "Unhandled exception in message handler");
                        }
                    }
                }
            }
            finally
            {
                if (!handlerOwnsDelivery)
                {
                    delivery.TakeIn();
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Commits the processing of a message.
    /// </summary>
    /// <param name="sender">The sender object</param>
    /// <param name="cancellationToken">Unused; the in-memory transport settles synchronously.</param>
    /// <returns>A completed task</returns>
    public ValueTask CommitAsync(object? sender, CancellationToken cancellationToken = default)
    {
        if (sender is Delivery delivery)
        {
            delivery.TrySettle();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Rejects the processing of a message, which comes back to this client after a delay, as a broker redelivers a
    /// rejected message to its consumer group. The delay starts at about a second and doubles with each redelivery up
    /// to 30 seconds, so a consumer whose circuit rejects every delivery does not spin on them. A message whose delay
    /// is still pending when the client stops or its queue is drained is dropped. A delivery settles once: rejecting one
    /// that was already committed or rejected does nothing.
    /// </summary>
    /// <param name="sender">The settlement token the delivery was handed to the callback with</param>
    /// <param name="cancellationToken">Unused; the redelivery is scheduled, not awaited.</param>
    /// <returns>A completed task</returns>
    public ValueTask RejectAsync(object? sender, CancellationToken cancellationToken = default)
    {
        return RejectAsync(sender, TimeSpan.Zero, CancellationToken.None);
    }

    // The redelivery is already scheduled rather than awaited, so the delivery is released at once instead of being
    // held for the core's delay and then delayed again.
    public ValueTask RejectAsync(object? sender, TimeSpan redeliveryDelay, CancellationToken cancellationToken)
    {
        // The listening loop already releases the delivery's concurrency slot when the callback returns; releasing it
        // here as well would grow the group's concurrency on every reject.
        if (sender is Delivery delivery && delivery.TrySettle() && Volatile.Read(ref _disposed) == 0)
        {
            _ = _RedeliverAfterDelayAsync(delivery, redeliveryDelay, Volatile.Read(ref _drainGeneration));
        }

        return ValueTask.CompletedTask;
    }

    // A callback that throws left the delivery unsettled unless it settled before throwing. A broker keeps such a
    // delivery and hands it over again, so an unsettled one takes the reject path's redelivery instead of being lost.
    private void _ReleaseFaultedDelivery(Delivery delivery, Exception exception, string reason)
    {
        var redelivered = delivery.TrySettle() && Volatile.Read(ref _disposed) == 0;
        if (redelivered)
        {
            _ = _RedeliverAfterDelayAsync(delivery, TimeSpan.Zero, Volatile.Read(ref _drainGeneration));
        }

        OnLogCallback?.Invoke(
            new LogMessageEventArgs
            {
                LogType = MqLogType.ExceptionReceived,
                Reason = redelivered
                    ? $"{reason}; message '{delivery.Message.Name}' will be redelivered: {exception}"
                    : $"{reason}: {exception}",
            }
        );
    }

    // Task.Delay throws ArgumentOutOfRangeException above uint.MaxValue - 1 ms (~49.7 days).
    private static readonly TimeSpan _MaxRedeliveryDelay = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private async Task _RedeliverAfterDelayAsync(Delivery delivery, TimeSpan minimumDelay, int drainGeneration)
    {
        try
        {
            // The core's own delay wins when it is longer.
            var delay = RedeliveryBackoff.RedeliveryDelay(delivery.DeliveryCount, Random.Shared);
            if (minimumDelay > delay)
            {
                delay = minimumDelay;
            }

            if (delay > _MaxRedeliveryDelay)
            {
                delay = _MaxRedeliveryDelay;
            }

            await Task.Delay(delay, _redeliveryClock, _disposeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ObjectDisposedException)
        {
            // Disposal raced the delay's start; the message goes with the client.
            return;
        }

        if (Volatile.Read(ref _drainGeneration) != drainGeneration)
        {
            return;
        }

        var redelivery = new Delivery(delivery.Message, delivery.DeliveryCount + 1, _queue);

        // A completed channel (the client was disposed) refuses the write as well, so a late redelivery is dropped.
        if (!_TryHandOver(redelivery) && Volatile.Read(ref _disposed) == 0)
        {
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ConsumeError,
                    Reason =
                        $"Pending message queue for group '{_groupId}' is full ({_MaxPendingMessages}); rejected message '{delivery.Message.Name}' dropped instead of redelivered.",
                }
            );
        }
    }

    private void _ReleaseSemaphore()
    {
        if (_groupConcurrent > 0)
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

    private void _ObserveBackgroundFault(Task task, Delivery delivery)
    {
        _ = task.ContinueWith(
            completedTask =>
            {
                var exception = completedTask.Exception?.GetBaseException();
                if (exception is not null)
                {
                    _ReleaseFaultedDelivery(delivery, exception, "Unhandled exception in concurrent message handler");
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }

    /// <inheritdoc />
    public async ValueTask PauseAsync(CancellationToken cancellationToken = default)
    {
        await _pauseGate.PauseAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask ResumeAsync(CancellationToken cancellationToken = default)
    {
        await _pauseGate.ResumeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Disposes the consumer client and unsubscribes from the queue, waiting up to 30 seconds for running handlers.
    /// </summary>
    /// <returns>A value task representing the disposal</returns>
    public ValueTask DisposeAsync()
    {
        return ShutdownAsync(_ShutdownDrainTimeout);
    }

    /// <summary>
    /// Stops taking messages, waits up to <paramref name="timeout"/> for running handlers to finish, then disposes the
    /// client. Messages still pending in the client are dropped with it.
    /// </summary>
    /// <param name="timeout">How long to wait for running handlers.</param>
    /// <param name="cancellationToken">Unused; the shutdown completes even when cancellation is requested.</param>
    /// <returns>A value task representing the shutdown</returns>
    public async ValueTask ShutdownAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Volatile.Read(ref _deliveryAwaitingStart)?.Drop();
        _pauseGate.Release();
        _ready.TrySetCanceled(CancellationToken.None);
        _messageQueue.Writer.TryComplete();
        _queue.Unsubscribe(_lane, _groupId, this);

        // Messages still pending go with the client; the queue no longer counts them in flight.
        _DropPendingDeliveries();

        // Drain running handlers before disposing the semaphore they release. Bounded so a stuck handler cannot block
        // shutdown; one that outlives the drain finishes against the disposed semaphore, which its release tolerates.
        try
        {
            await _inFlightHandlers.DrainAsync(timeout, _redeliveryClock).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Handler faults are already surfaced by _ObserveBackgroundFault; on a drain timeout or fault, log and
            // proceed, because shutdown must never block or throw.
            OnLogCallback?.Invoke(
                new LogMessageEventArgs
                {
                    LogType = MqLogType.ExceptionReceived,
                    Reason = $"Timed out or faulted draining in-flight in-memory handlers during shutdown: {ex}",
                }
            );
        }

        _semaphore.Dispose();
        await _disposeCts.CancelAsync().ConfigureAwait(false);
        _disposeCts.Dispose();
    }

    /// <summary>A message handed to the consumer callback, and the settlement token that callback passes back.</summary>
    /// <param name="message">The delivered message.</param>
    /// <param name="deliveryCount">How many times the message has been delivered, this delivery included.</param>
    /// <param name="queue">The queue that counts the delivery outstanding until a consumer takes it in.</param>
    private sealed class Delivery(TransportMessage message, long deliveryCount, MemoryQueue queue)
    {
        private const int _Pending = 0;
        private const int _Started = 1;
        private const int _Dropped = 2;

        private int _settled;
        private int _takenIn;
        private int _start;

        public TransportMessage Message { get; } = message;

        /// <summary>How many times the message has been delivered, this delivery included.</summary>
        public long DeliveryCount { get; } = deliveryCount;

        /// <summary>
        /// Marks the delivery settled. Only the first commit, reject, or callback fault wins, so a delivery is never
        /// redelivered twice and a settled one is never redelivered by a later fault.
        /// </summary>
        public bool TrySettle()
        {
            // The consumer settles a delivery only after it stores the received row, or decides it needs none.
            TakeIn();

            return Interlocked.Exchange(ref _settled, 1) == 0;
        }

        /// <summary>
        /// Claims the delivery for the consumer callback, or returns <see langword="false"/> when a drain dropped it
        /// first. One of the two wins, so a dropped delivery never runs and a running one is never counted as dropped.
        /// </summary>
        public bool TryStart() => Interlocked.CompareExchange(ref _start, _Started, _Pending) == _Pending;

        /// <summary>Drops the delivery unless the consumer callback already claimed it.</summary>
        public void Drop()
        {
            if (Interlocked.CompareExchange(ref _start, _Dropped, _Pending) == _Pending)
            {
                TakeIn();
            }
        }

        /// <summary>
        /// Stops counting the delivery outstanding on its queue: it settled, its callback ended, or it was dropped. Only
        /// the first call counts, whichever path makes it.
        /// </summary>
        public void TakeIn()
        {
            if (Interlocked.Exchange(ref _takenIn, 1) == 0)
            {
                queue.DeliveryTakenIn();
            }
        }
    }
}
