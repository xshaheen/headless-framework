// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;

namespace Headless.Messaging.Testing;

/// <summary>
/// Thread-safe store that records messages observed by the test harness and provides
/// signal-based async waiting for message observation.
/// </summary>
internal sealed class MessageObservationStore(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentQueue<RecordedMessage> _published = new();
    private readonly ConcurrentQueue<RecordedMessage> _consumed = new();
    private readonly ConcurrentQueue<RecordedMessage> _faulted = new();
    private readonly ConcurrentQueue<RecordedMessage> _terminal = new();
    private readonly ConcurrentQueue<RecordedStorageTransition> _outboxTransitions = new();
    private readonly ConcurrentQueue<RecordedStorageTransition> _inboxTransitions = new();

    private readonly ConcurrentDictionary<
        (Type, MessageObservationType, MessageLane),
        ConcurrentQueue<RecordedMessage>
    > _typeIndex = [];

    private readonly ConcurrentDictionary<
        (Type, MessageObservationType),
        ConcurrentQueue<RecordedMessage>
    > _typeOnlyIndex = [];

    private readonly List<WaiterEntry> _waiters = [];
    private readonly List<StorageWaiterEntry> _storageWaiters = [];
    private readonly Lock _stateLock = new();
    private readonly Lock _waitersLock = new();

    private readonly Lock _publishedArrivalsLock = new();
    private readonly Dictionary<string, PublishedArrival> _publishedArrivals = [with(StringComparer.Ordinal)];

    private long _generation;

    /// <summary>
    /// Counts the resets this store has seen. The recording transports stamp it on every send so the recording
    /// consume pipeline can tell a message from the current round apart from one sent before the last
    /// <see cref="Clear"/>, whose Published record no longer exists.
    /// </summary>
    public long Generation => Volatile.Read(ref _generation);

    /// <summary>Gets all published messages recorded so far. Each access allocates a snapshot array.</summary>
    public IReadOnlyCollection<RecordedMessage> Published => _published.ToArray();

    /// <summary>Gets all consumed messages recorded so far. Each access allocates a snapshot array.</summary>
    public IReadOnlyCollection<RecordedMessage> Consumed => _consumed.ToArray();

    /// <summary>Gets all faulted messages recorded so far. Each access allocates a snapshot array.</summary>
    public IReadOnlyCollection<RecordedMessage> Faulted => _faulted.ToArray();

    /// <summary>Gets all messages recorded as failed for good so far. Each access allocates a snapshot array.</summary>
    public IReadOnlyCollection<RecordedMessage> Terminal => _terminal.ToArray();

    /// <summary>Gets all outbox storage transitions recorded so far. Each access allocates a snapshot array.</summary>
    public IReadOnlyCollection<RecordedStorageTransition> OutboxTransitions => _outboxTransitions.ToArray();

    /// <summary>Gets all inbox storage transitions recorded so far. Each access allocates a snapshot array.</summary>
    public IReadOnlyCollection<RecordedStorageTransition> InboxTransitions => _inboxTransitions.ToArray();

    /// <summary>Records a message and signals any waiting tasks that match.</summary>
    public void Record(RecordedMessage message, MessageObservationType type, long? expectedGeneration = null)
    {
        long recordedGeneration;
        lock (_stateLock)
        {
            recordedGeneration = Volatile.Read(ref _generation);
            if (expectedGeneration is { } expected && recordedGeneration != expected)
            {
                return;
            }

            var queue = _GetQueue(type);
            queue.Enqueue(message);
            _typeIndex.GetOrAdd((message.MessageType, type, message.Lane), static _ => new()).Enqueue(message);
            _typeOnlyIndex.GetOrAdd((message.MessageType, type), static _ => new()).Enqueue(message);
        }

        if (type is MessageObservationType.Published && message.MessageId.Length > 0)
        {
            // Keep the arrival entry signaled for the round until Clear(): the send thread can record Published before
            // a consumer waits, and fan-out consumers or retries on the same MessageId all wait on the same record.
            PublishedArrival? arrival = null;
            lock (_publishedArrivalsLock)
            {
                if (Generation == recordedGeneration)
                {
                    if (!_publishedArrivals.TryGetValue(message.MessageId, out arrival))
                    {
                        arrival = new PublishedArrival();
                        _publishedArrivals[message.MessageId] = arrival;
                    }

                    arrival.IsPublished = true;
                }
            }

            arrival?.Signal.TrySetResult();
        }

        // Snapshot candidates under lock, evaluate predicates outside to avoid
        // holding the lock during potentially expensive user predicates.
        List<WaiterEntry>? candidates;

        lock (_waitersLock)
        {
            if (Generation != recordedGeneration)
            {
                return;
            }

            candidates = _waiters.Count == 0 ? null : [.. _waiters];
        }

        if (candidates is null)
        {
            return;
        }

        foreach (var waiter in candidates)
        {
            if (
                waiter.Type != type
                || (waiter.Lane is not null && waiter.Lane != message.Lane)
                || !waiter.MessageType.IsAssignableFrom(message.MessageType)
            )
            {
                continue;
            }

            bool matched;
            try
            {
                matched = waiter.Predicate is null || waiter.Predicate(message.Message);
            }
#pragma warning disable CA1031 // Caller predicate faults belong to that waiter, never to the delivery thread or sibling waiters.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (waiter.Tcs.TrySetException(ex))
                {
                    lock (_waitersLock)
                    {
                        _waiters.Remove(waiter);
                    }
                }

                continue;
            }

            if (matched && waiter.Tcs.TrySetResult(message))
            {
                lock (_waitersLock)
                {
                    _waiters.Remove(waiter);
                }
            }
        }
    }

    /// <summary>Records a post-commit storage status transition and signals any matching waiters.</summary>
    public void RecordStorageTransition(RecordedStorageTransition transition, long? expectedGeneration = null)
    {
        long recordedGeneration;
        lock (_stateLock)
        {
            recordedGeneration = Volatile.Read(ref _generation);
            if (expectedGeneration is { } expected && recordedGeneration != expected)
            {
                return;
            }

            var queue = _GetStorageQueue(transition.Direction);
            queue.Enqueue(transition);
        }

        List<StorageWaiterEntry>? candidates;

        lock (_waitersLock)
        {
            if (Generation != recordedGeneration)
            {
                return;
            }

            candidates = _storageWaiters.Count == 0 ? null : [.. _storageWaiters];
        }

        if (candidates is null)
        {
            return;
        }

        foreach (var waiter in candidates)
        {
            if (
                waiter.Direction != transition.Direction
                || waiter.Status != transition.Status
                || (waiter.Lane is not null && waiter.Lane != transition.Lane)
                || !waiter.MessageType.IsAssignableFrom(transition.MessageType)
            )
            {
                continue;
            }

            bool matched;
            try
            {
                matched = waiter.Predicate is null || waiter.Predicate(transition);
            }
#pragma warning disable CA1031 // Caller predicate faults belong to that waiter, never to the storage observer or sibling waiters.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                if (waiter.Tcs.TrySetException(ex))
                {
                    lock (_waitersLock)
                    {
                        _storageWaiters.Remove(waiter);
                    }
                }

                continue;
            }

            if (matched && waiter.Tcs.TrySetResult(transition))
            {
                lock (_waitersLock)
                {
                    _storageWaiters.Remove(waiter);
                }
            }
        }
    }

    /// <summary>
    /// Waits asynchronously for a message of the specified type and observation kind to be recorded.
    /// Returns immediately if a matching message already exists in the store.
    /// </summary>
    /// <param name="messageType">The CLR type to match (assignability check).</param>
    /// <param name="type">The observation bucket to search.</param>
    /// <param name="predicate">Optional additional filter applied to the deserialized payload. Must be side-effect-free.</param>
    /// <param name="timeout">Maximum time to wait before throwing <see cref="MessageObservationTimeoutException"/>.</param>
    /// <param name="cancellationToken">Token to cancel the wait (propagates as <see cref="OperationCanceledException"/>).</param>
    /// <returns>The first matching <see cref="RecordedMessage"/>.</returns>
    /// <exception cref="MessageObservationTimeoutException">Thrown when <paramref name="timeout"/> elapses without a match.</exception>
    public async Task<RecordedMessage> WaitForAsync(
        Type messageType,
        MessageObservationType type,
        MessageLane? lane,
        Func<object, bool>? predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken = default
    )
    {
        var tcs = new TaskCompletionSource<RecordedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Check existing messages first before registering a waiter (fast path)
        var existing = _FindExisting(messageType, type, lane, predicate);
        if (existing != null)
        {
            return existing;
        }

        var entry = new WaiterEntry(messageType, type, lane, predicate, tcs);

        lock (_waitersLock)
        {
            // Double-check after acquiring lock to avoid a race with Record()
            existing = _FindExisting(messageType, type, lane, predicate);
            if (existing != null)
            {
                return existing;
            }

            _waiters.Add(entry);
        }

        var startedAt = _timeProvider.GetTimestamp();

        try
        {
            return await tcs.Task.WaitAsync(timeout, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            var elapsed = _timeProvider.GetElapsedTime(startedAt);
            var observed = _GetQueue(type).ToArray();
            throw new MessageObservationTimeoutException(
                messageType,
                type,
                elapsed,
                observed,
                hasPredicate: predicate is not null || lane is not null
            );
        }
        finally
        {
            lock (_waitersLock)
            {
                _waiters.Remove(entry);
            }
        }
    }

    /// <summary>
    /// Waits asynchronously for a post-commit outbox or inbox storage transition matching the requested
    /// message type, direction, status, and optional filters.
    /// </summary>
    public async Task<RecordedStorageTransition> WaitForStorageTransitionAsync(
        Type messageType,
        MessageType direction,
        StatusName status,
        MessageLane? lane,
        Func<RecordedStorageTransition, bool>? predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken = default
    )
    {
        var tcs = new TaskCompletionSource<RecordedStorageTransition>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );

        var existing = _FindExistingStorageTransition(messageType, direction, status, lane, predicate);
        if (existing is not null)
        {
            return existing;
        }

        var entry = new StorageWaiterEntry(messageType, direction, status, lane, predicate, tcs);

        lock (_waitersLock)
        {
            existing = _FindExistingStorageTransition(messageType, direction, status, lane, predicate);
            if (existing is not null)
            {
                return existing;
            }

            _storageWaiters.Add(entry);
        }

        var startedAt = _timeProvider.GetTimestamp();

        try
        {
            return await tcs.Task.WaitAsync(timeout, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            var elapsed = _timeProvider.GetElapsedTime(startedAt);
            var observed = _GetStorageQueue(direction).ToArray();
            var observationType =
                direction == MessageType.Publish
                    ? MessageObservationType.OutboxStatus
                    : MessageObservationType.InboxStatus;
            throw new MessageObservationTimeoutException(
                messageType,
                observationType,
                status,
                elapsed,
                observed,
                hasPredicate: predicate is not null || lane is not null
            );
        }
        finally
        {
            lock (_waitersLock)
            {
                _storageWaiters.Remove(entry);
            }
        }
    }

    internal Task<RecordedStorageTransition> WaitForConsumerInboxStatusAsync<T>(
        StatusName status,
        string consumerIdentity,
        Func<T, bool>? predicate,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(consumerIdentity);

        return WaitForStorageTransitionAsync(
            typeof(T),
            MessageType.Subscribe,
            status,
            lane: null,
            transition =>
                transition.Headers.TryGetValue(Headers.ConsumerIdentity, out var identity)
                && string.Equals(identity, consumerIdentity, StringComparison.Ordinal)
                && (predicate is null || predicate((T)transition.Message)),
            timeout,
            cancellationToken
        );
    }

    /// <summary>
    /// Completes once the Published observation for <paramref name="messageId"/> has been recorded, or once
    /// <paramref name="timeout"/> elapses. The in-memory transport hands a message to its consumer inside the send,
    /// before the sending thread records Published, so the consume pipeline awaits this to keep a message's Published
    /// observation ahead of its Consumed or Faulted one.
    /// </summary>
    public Task WaitForPublishedRecordAsync(string messageId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        PublishedArrival arrival;
        lock (_publishedArrivalsLock)
        {
            if (!_publishedArrivals.TryGetValue(messageId, out arrival!))
            {
                arrival = new PublishedArrival();
                _publishedArrivals[messageId] = arrival;
            }

            if (arrival.IsPublished)
            {
                return Task.CompletedTask;
            }

            arrival.ActiveWaiters++;
        }

        return _AwaitPublishedArrivalAsync(messageId, arrival, timeout, cancellationToken);
    }

    private async Task _AwaitPublishedArrivalAsync(
        string messageId,
        PublishedArrival arrival,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await arrival.Signal.Task.WaitAsync(timeout, _timeProvider, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The consumer must still run; a Published record that never arrives shows up in the test's own assertions.
        }
        finally
        {
            // Keep completed Published entries for the rest of the round so fan-out consumers and retries return
            // immediately; only reclaim an uncompleted entry once its last waiter exits so timed-out or canceled waits
            // neither leak entries nor strand another concurrent waiter on the same message id.
            lock (_publishedArrivalsLock)
            {
                arrival.ActiveWaiters--;
                if (
                    !arrival.IsPublished
                    && arrival.ActiveWaiters == 0
                    && _publishedArrivals.TryGetValue(messageId, out var current)
                    && ReferenceEquals(current, arrival)
                )
                {
                    _publishedArrivals.Remove(messageId);
                }
            }
        }
    }

    /// <summary>Clears all recorded messages and cancels pending waiters.</summary>
    public void Clear()
    {
        lock (_stateLock)
        {
            Interlocked.Increment(ref _generation);

            while (_published.TryDequeue(out _)) { }

            while (_consumed.TryDequeue(out _)) { }

            while (_faulted.TryDequeue(out _)) { }

            while (_terminal.TryDequeue(out _)) { }

            while (_outboxTransitions.TryDequeue(out _)) { }

            while (_inboxTransitions.TryDequeue(out _)) { }

            _typeIndex.Clear();
            _typeOnlyIndex.Clear();
        }

        // A consumer already waiting for a Published record belongs to the round being cleared; release it now so the
        // consumer thread is not held for the full wait budget by a record that can no longer arrive.
        List<TaskCompletionSource>? pendingArrivals = null;
        lock (_publishedArrivalsLock)
        {
            if (_publishedArrivals.Count > 0)
            {
                foreach (var arrival in _publishedArrivals.Values)
                {
                    if (!arrival.IsPublished)
                    {
                        (pendingArrivals ??= []).Add(arrival.Signal);
                    }
                }

                _publishedArrivals.Clear();
            }
        }

        if (pendingArrivals is not null)
        {
            foreach (var signal in pendingArrivals)
            {
                signal.TrySetResult();
            }
        }

        lock (_waitersLock)
        {
            foreach (var waiter in _waiters)
            {
                waiter.Tcs.TrySetException(
                    new InvalidOperationException(
                        "MessagingTestHarness.ResetAsync() was called while a WaitFor* operation was pending."
                    )
                );
            }

            _waiters.Clear();

            foreach (var waiter in _storageWaiters)
            {
                waiter.Tcs.TrySetException(
                    new InvalidOperationException(
                        "MessagingTestHarness.ResetAsync() was called while a WaitFor* operation was pending."
                    )
                );
            }

            _storageWaiters.Clear();
        }
    }

    private sealed class PublishedArrival
    {
        public TaskCompletionSource Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ActiveWaiters { get; set; }

        public bool IsPublished { get; set; }
    }

    private RecordedMessage? _FindExisting(
        Type messageType,
        MessageObservationType type,
        MessageLane? lane,
        Func<object, bool>? predicate
    )
    {
        // Fast path: exact type match avoids scanning all messages
        if (
            lane is { } concreteMessageLane
            && _typeIndex.TryGetValue((messageType, type, concreteMessageLane), out var indexed)
        )
        {
            var match = indexed.FirstOrDefault(m => predicate == null || predicate(m.Message));
            if (match != null)
            {
                return match;
            }
        }
        else if (lane is null && _typeOnlyIndex.TryGetValue((messageType, type), out var typeIndexed))
        {
            var match = typeIndexed.FirstOrDefault(m => predicate == null || predicate(m.Message));
            if (match != null)
            {
                return match;
            }
        }

        // Assignability scan for polymorphic queries and index-race fallback
        return _GetQueue(type)
            .FirstOrDefault(m =>
                (lane is null || lane == m.Lane)
                && messageType.IsAssignableFrom(m.MessageType)
                && (predicate == null || predicate(m.Message))
            );
    }

    private RecordedStorageTransition? _FindExistingStorageTransition(
        Type messageType,
        MessageType direction,
        StatusName status,
        MessageLane? lane,
        Func<RecordedStorageTransition, bool>? predicate
    )
    {
        return _GetStorageQueue(direction)
            .FirstOrDefault(t =>
                t.Status == status
                && (lane is null || lane == t.Lane)
                && messageType.IsAssignableFrom(t.MessageType)
                && (predicate == null || predicate(t))
            );
    }

    private ConcurrentQueue<RecordedStorageTransition> _GetStorageQueue(MessageType direction)
    {
        return direction switch
        {
            MessageType.Publish => _outboxTransitions,
            MessageType.Subscribe => _inboxTransitions,
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, message: null),
        };
    }

    private ConcurrentQueue<RecordedMessage> _GetQueue(MessageObservationType type)
    {
        return type switch
        {
            MessageObservationType.Published => _published,
            MessageObservationType.Consumed => _consumed,
            MessageObservationType.Faulted => _faulted,
            MessageObservationType.Terminal => _terminal,
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, message: null),
        };
    }

    internal DateTimeOffset GetUtcNow()
    {
        return _timeProvider.GetUtcNow();
    }

    private sealed record WaiterEntry(
        Type MessageType,
        MessageObservationType Type,
        MessageLane? Lane,
        Func<object, bool>? Predicate,
        TaskCompletionSource<RecordedMessage> Tcs
    );

    private sealed record StorageWaiterEntry(
        Type MessageType,
        MessageType Direction,
        StatusName Status,
        MessageLane? Lane,
        Func<RecordedStorageTransition, bool>? Predicate,
        TaskCompletionSource<RecordedStorageTransition> Tcs
    );
}
