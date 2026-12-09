// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Processor;

/// <summary>
/// The dispatch stage of batch consumers on one host: it gathers admitted messages into batches and hands each closed
/// batch to <see cref="IConsumeBatchExecutor"/>, at most the consumer's concurrency of batches at a time.
/// </summary>
/// <remarks>
/// <para>
/// A batch holds messages of one consumer, one message type, and one tenant; messages that name no tenant form a group
/// of their own. A batch closes when it reaches the consumer's maximum size, when the maximum wait has passed since its
/// first message arrived (later messages never extend it), when the host stops, or when the consumer's buffer fills
/// with nothing closed to free room, which closes its oldest open batch at once. A message that carries the consumer's
/// half-open circuit probe skips the wait and runs alone. Closed batches take a free slot oldest first, by the arrival
/// of their first message, so a busy tenant cannot starve a quiet one.
/// </para>
/// <para>
/// A hand-over returns once the message is buffered. The buffer holds at most the maximum size times the concurrency,
/// so a hand-over waits only while every slot is busy and the closed batches fill the buffer. Batches run on threads of
/// their own, never on the caller's, and the batcher holds no lock while it calls the executor or the store, so a
/// transport callback never waits on a client's own shutdown, pause, or resume.
/// </para>
/// <para>
/// A buffered message is stored and acknowledged, and its row falls due for retry pickup once its dispatch grace runs
/// out, so the buffer's rows are kept out of pickup until they run. A batch that closes while its circuit is open is
/// not run: its rows are put back until the open period ends. When the host stops, every open batch closes and the
/// closed batches run until the shutdown deadline; rows not yet handed to the executor by then are put back due at once.
/// </para>
/// </remarks>
#pragma warning disable CA1001 // Disposing would make the code worse: the token source holds no timer or handle, its deadline timer lives and dies in the stop, and a dispose would fault a batch still reading its token.
internal sealed class ConsumerBatcher
#pragma warning restore CA1001
{
    private readonly ConcurrentDictionary<string, ConsumerBuffer> _consumers = new(StringComparer.Ordinal);
    private readonly IConsumeBatchExecutor _executor;

    private readonly Func<
        IReadOnlyList<MediumMessage>,
        TimeSpan,
        CancellationToken,
        ValueTask<IReadOnlyList<ReceivedRowResult>>
    > _deferMany;

    private readonly WaitingRows _waiting;
    private readonly ICircuitBreakerStateManager? _circuitBreaker;
    private readonly TimeProvider _clock;
    private readonly TimeProvider _backoffClock;
    private readonly TimeSpan _putBackBound;
    private readonly ILogger _logger;
    private readonly Lock _sync = new();
    private readonly Lock _stopGate = new();

    // Fires at the shutdown deadline; every batch the executor runs holds its token.
    private readonly CancellationTokenSource _abort = new();

    // Closed batches neither finished nor put back; guarded by _sync.
    private int _pending;
    private TaskCompletionSource? _drained;
    private Task? _stopTask;
    private volatile bool _stopped;

    /// <summary>Creates the batcher of one dispatcher start.</summary>
    /// <param name="executor">Runs one closed batch.</param>
    /// <param name="deferMany">
    /// Puts off retry pickup of buffered rows; <see cref="IDataStorage.DeferReceivedDispatchesAsync"/>.
    /// </param>
    /// <param name="renew">
    /// Renews the claim of a waiting row that holds one; <see cref="IDataStorage.RenewReceiveLeaseAsync"/>.
    /// </param>
    /// <param name="policy">The retry policy that sets the pickup grace and the keeper's cadence.</param>
    /// <param name="clock">The app clock the batch windows, the keeper, and the shutdown deadline run on.</param>
    /// <param name="backoffClock">The clock that bounds each store call.</param>
    /// <param name="circuitBreaker">The host's circuit breaker, or <see langword="null"/> when it has none.</param>
    /// <param name="logger">The logger.</param>
#pragma warning disable IDE0290 // Fix makes the code worse: a primary constructor would hold eight parameters the class mostly passes on.
    public ConsumerBatcher(
        IConsumeBatchExecutor executor,
        Func<
            IReadOnlyList<MediumMessage>,
            TimeSpan,
            CancellationToken,
            ValueTask<IReadOnlyList<ReceivedRowResult>>
        > deferMany,
        Func<MediumMessage, TimeSpan, CancellationToken, ValueTask<bool>> renew,
        RetryPolicyOptions policy,
        TimeProvider clock,
        TimeProvider backoffClock,
        ICircuitBreakerStateManager? circuitBreaker,
        ILogger logger
    )
    {
        _executor = executor;
        _deferMany = deferMany;
        _circuitBreaker = circuitBreaker;
        _clock = clock;
        _backoffClock = backoffClock;
        _logger = logger;

        // A put-back that takes longer than the grace is moot: the retry pickup takes the row by then anyway.
        _putBackBound = policy.InitialDispatchGrace;
        _waiting = new WaitingRows(
            async (message, delay, cancellationToken) =>
                (await deferMany([message], delay, cancellationToken).ConfigureAwait(false))[0].IsApplied,
            renew,
            policy,
            clock,
            backoffClock,
            logger,
            deferMany
        );
    }
#pragma warning restore IDE0290

    /// <summary>Buffers <paramref name="message"/> for its batch consumer, waiting only while the buffer is full.</summary>
    /// <returns>
    /// <see langword="true"/> once the message is buffered; <see langword="false"/> when the batcher already stopped, so
    /// the row stays stored for the retry pickup.
    /// </returns>
    /// <exception cref="OperationCanceledException">
    /// <paramref name="cancellationToken"/> was canceled while waiting for room; the row stays stored for the retry
    /// pickup.
    /// </exception>
    public async ValueTask<bool> EnqueueAsync(
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        CancellationToken cancellationToken
    )
    {
        if (_stopped)
        {
            _ReleaseProbe(descriptor, message);
            return false;
        }

        // Keyed by lane and identity, as the consumer's circuit is: every message type of the identity shares its
        // slots and its buffer.
        var consumer = _consumers.GetOrAdd(
            descriptor.CircuitBreakerKey,
            static (_, state) => new ConsumerBuffer(state.BatchMaxSize, state.BatchMaxWait, state.Concurrency),
            descriptor
        );

        try
        {
            await consumer.Room.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ReleaseProbe(descriptor, message);
            throw;
        }

        var key = new GroupKey(descriptor, TenantContextScope.ResolveTenantId(message.Origin.Headers, _logger));
        var halfOpen = _circuitBreaker?.GetState(descriptor.CircuitBreakerKey) is CircuitBreakerState.HalfOpen;
        var row = new WaitingRow(message);
        List<ClosedBatch>? starts;
        lock (consumer.Sync)
        {
            if (_stopped)
            {
                consumer.Room.Release();
                _ReleaseProbe(descriptor, message);
                return false;
            }

            consumer.Buffered++;
            if (halfOpen)
            {
                // The circuit waits on this probe, so it goes ahead of every batch already waiting for a slot.
                _ReadyLocked(
                    consumer,
                    new ClosedBatch(consumer, key, [row], ConsumeBatchCompletion.HalfOpen),
                    long.MinValue + consumer.NextSequence++
                );
            }
            else
            {
                if (!consumer.Open.TryGetValue(key, out var group))
                {
                    group = new OpenGroup(key, consumer.NextGeneration++, consumer.NextSequence++);
                    consumer.Open.Add(key, group);

                    // One shot from the first message, never re-armed: later messages do not extend the wait.
                    group.Window = _clock.CreateTimer(
                        static state => ((WindowElapsed)state!).Fire(),
                        new WindowElapsed(this, consumer, key, group.Generation),
                        consumer.MaxWait,
                        Timeout.InfiniteTimeSpan
                    );
                }

                group.Rows.Add(row);
                if (group.Rows.Count >= consumer.MaxSize)
                {
                    _CloseLocked(consumer, group, ConsumeBatchCompletion.Size);
                }
            }

            _waiting.Add(row);
            starts = _PumpLocked(consumer);
        }

        _Start(starts);
        return true;
    }

    /// <summary>
    /// Closes every open batch at once, as if its wait had passed, and hands it to a free slot without the clock moving;
    /// a test on a frozen clock uses it instead of advancing past the maximum wait.
    /// </summary>
    /// <returns>A task that completes once no closed batch is waiting for a slot or running.</returns>
    public Task FlushAsync()
    {
        foreach (var consumer in _consumers.Values)
        {
            List<ClosedBatch>? starts;
            lock (consumer.Sync)
            {
                // A stopping batcher closes its open batches itself.
                if (_stopped)
                {
                    break;
                }

                foreach (var group in consumer.Open.Values.ToArray())
                {
                    _CloseLocked(consumer, group, ConsumeBatchCompletion.Time);
                }

                starts = _PumpLocked(consumer);
            }

            _Start(starts);
        }

        return _WhenDrainedAsync();
    }

    /// <summary>
    /// Closes every open batch, runs the closed batches until <paramref name="timeout"/> passes, puts back due at once
    /// the rows still waiting for a slot then, and completes once every batch that started has finished. Later calls
    /// return the first call's task.
    /// </summary>
    /// <param name="timeout">How long the closed batches may still start; the executor's token fires when it passes.</param>
    public Task StopAsync(TimeSpan timeout)
    {
        // Its own gate: the stop takes each consumer's lock before its first await, and a consumer's lock is taken before
        // the pending count's.
        lock (_stopGate)
        {
            return _stopTask ??= _StopAsync(timeout);
        }
    }

    private async Task _StopAsync(TimeSpan timeout)
    {
        _stopped = true;

        foreach (var consumer in _consumers.Values)
        {
            List<ClosedBatch>? starts;
            lock (consumer.Sync)
            {
                foreach (var group in consumer.Open.Values.ToArray())
                {
                    _CloseLocked(consumer, group, ConsumeBatchCompletion.Shutdown);
                }

                starts = _PumpLocked(consumer);
            }

            _Start(starts);
        }

        // The deadline's timer is armed here and disposed when the stop ends, so a stopped host leaves no wait on its
        // clock. It cancels the batches' token off the timer's thread, so no executor continuation runs on it.
        using var deadlineTimer = timeout > TimeSpan.Zero ? new CancellationTokenSource(timeout, _clock) : null;
        if (deadlineTimer is null)
        {
            await _abort.CancelAsync().ConfigureAwait(false);
        }

        await using var forward =
            deadlineTimer?.Token.UnsafeRegister(
                static state => _ = ((CancellationTokenSource)state!).CancelAsync(),
                _abort
            )
            ?? default;

        var deadline = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (
            _abort.Token.UnsafeRegister(static state => ((TaskCompletionSource)state!).TrySetResult(), deadline)
        )
        {
            _ = await Task.WhenAny(_WhenDrainedAsync(), deadline.Task).ConfigureAwait(false);
        }

        await _PutBackUnstartedAsync().ConfigureAwait(false);
        await _WhenDrainedAsync().ConfigureAwait(false);
        await _waiting.StopAsync().ConfigureAwait(false);
    }

    /// <summary>Puts back, due at once, every closed batch that the shutdown deadline found still waiting for a slot.</summary>
    private async Task _PutBackUnstartedAsync()
    {
        var unstarted = new List<ClosedBatch>();
        foreach (var consumer in _consumers.Values)
        {
            lock (consumer.Sync)
            {
                while (consumer.Ready.TryDequeue(out var batch, out _))
                {
                    consumer.Buffered -= batch.Rows.Count;
                    unstarted.Add(batch);
                }
            }
        }

        if (unstarted.Count == 0)
        {
            return;
        }

        foreach (var batch in unstarted)
        {
            batch.Consumer.Room.Release(batch.Rows.Count);
            await _waiting.TakeAsync(batch.Rows).ConfigureAwait(false);
            foreach (var row in batch.Rows)
            {
                _ReleaseProbe(batch.Key.Descriptor, row.Message);
            }
        }

        // One call per consumer, not per batch: a rolling deploy then costs a statement or two per host.
        foreach (var consumer in unstarted.GroupBy(static batch => batch.Consumer))
        {
            await _DeferAsync(
                    [.. consumer.SelectMany(static batch => batch.Rows).Select(static row => row.Message)],
                    TimeSpan.Zero,
                    consumer.First().Key.Descriptor
                )
                .ConfigureAwait(false);
        }

        foreach (var _ in unstarted)
        {
            _Finished();
        }
    }

    private Task _WhenDrainedAsync()
    {
        lock (_sync)
        {
            if (_pending == 0)
            {
                return Task.CompletedTask;
            }

            _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _drained.Task;
        }
    }

    private void _Finished()
    {
        lock (_sync)
        {
            if (--_pending == 0)
            {
                _drained?.TrySetResult();
                _drained = null;
            }
        }
    }

    /// <summary>Closes the group of <paramref name="key"/> when its window ends, unless that group already closed.</summary>
    private void _OnWindowElapsed(ConsumerBuffer consumer, GroupKey key, long generation)
    {
        try
        {
            List<ClosedBatch>? starts;
            lock (consumer.Sync)
            {
                // A timer that fired as its group closed, or one left from an earlier group of the same key, must not
                // close the group open now.
                if (!consumer.Open.TryGetValue(key, out var group) || group.Generation != generation)
                {
                    return;
                }

                _CloseLocked(consumer, group, ConsumeBatchCompletion.Time);
                starts = _PumpLocked(consumer);
            }

            _Start(starts);
        }
#pragma warning disable CA1031 // A timer callback has no caller to throw to; the batch still closes on the next trigger.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.ConsumeBatchWindowCloseFailed(exception, key.Descriptor.ResolvedConsumerIdentity);
        }
    }

    private void _CloseLocked(ConsumerBuffer consumer, OpenGroup group, ConsumeBatchCompletion completion)
    {
        consumer.Open.Remove(group.Key);
        group.Window?.Dispose();
        _ReadyLocked(consumer, new ClosedBatch(consumer, group.Key, group.Rows, completion), group.FirstSequence);
    }

    private void _ReadyLocked(ConsumerBuffer consumer, ClosedBatch batch, long priority)
    {
        consumer.Ready.Enqueue(batch, priority);
        lock (_sync)
        {
            _pending++;
        }
    }

    /// <summary>
    /// Hands closed batches to free slots, oldest first, and closes the oldest open group early when the buffer is full
    /// and nothing closed is left to free room; call under the consumer's lock and start what it returns after.
    /// </summary>
    private List<ClosedBatch>? _PumpLocked(ConsumerBuffer consumer)
    {
        List<ClosedBatch>? starts = null;
        while (true)
        {
            while (consumer.Running < consumer.Concurrency && consumer.Ready.TryDequeue(out var batch, out _))
            {
                consumer.Running++;
                consumer.Buffered -= batch.Rows.Count;
                (starts ??= []).Add(batch);
            }

            // Without this, open groups of more tenants than slots fill the buffer below the maximum size, and intake
            // stalls until the oldest window ends.
            if (
                consumer.Buffered < consumer.Capacity
                || consumer.Ready.Count > 0
                || _Oldest(consumer) is not { } oldest
            )
            {
                return starts;
            }

            _CloseLocked(consumer, oldest, ConsumeBatchCompletion.Pressure);
        }
    }

    private static OpenGroup? _Oldest(ConsumerBuffer consumer)
    {
        OpenGroup? oldest = null;
        foreach (var group in consumer.Open.Values)
        {
            if (oldest is null || group.FirstSequence < oldest.FirstSequence)
            {
                oldest = group;
            }
        }

        return oldest;
    }

    private void _Start(List<ClosedBatch>? starts)
    {
        if (starts is null)
        {
            return;
        }

        foreach (var batch in starts)
        {
            // Released outside the consumer's lock, so a hand-over the room wakes never runs under it.
            batch.Consumer.Room.Release(batch.Rows.Count);
            _ = Task.Run(() => _RunAsync(batch));
        }
    }

    /// <summary>Runs one batch in its slot, then gives the slot to the next closed batch.</summary>
    private async Task _RunAsync(ClosedBatch batch)
    {
        var descriptor = batch.Key.Descriptor;
        var messages = batch.Rows.Select(static row => row.Message).ToArray();
        try
        {
            await _waiting.TakeAsync(batch.Rows).ConfigureAwait(false);

            if (_abort.IsCancellationRequested)
            {
                await _PutBackAsync(descriptor, messages, TimeSpan.Zero).ConfigureAwait(false);
                return;
            }

            if (_circuitBreaker?.GetSnapshot(descriptor.CircuitBreakerKey) is { State: CircuitBreakerState.Open } open)
            {
                var delay =
                    open.EstimatedRemainingOpenDuration is { } remaining && remaining > TimeSpan.Zero
                        ? remaining
                        : TimeSpan.Zero;
                _logger.ConsumeBatchDeferredWhileCircuitOpen(
                    messages.Length,
                    descriptor.ResolvedConsumerIdentity,
                    delay
                );
                await _PutBackAsync(descriptor, messages, delay).ConfigureAwait(false);
                return;
            }

            try
            {
                await _executor
                    .ExecuteAsync(
                        new ClosedConsumeBatch(descriptor, messages, batch.Key.TenantId, batch.Completion),
                        _abort.Token
                    )
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_abort.IsCancellationRequested)
            {
                // The deadline passed: rows the executor never leased fall due now; the store refuses the leased ones.
                await _PutBackAsync(descriptor, messages, TimeSpan.Zero).ConfigureAwait(false);
            }
        }
#pragma warning disable CA1031 // The slot outlives one batch: a fault here must not strand the batches waiting behind it.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.ConsumeBatchDispatchFailed(exception, messages.Length, descriptor.ResolvedConsumerIdentity);
        }
        finally
        {
            List<ClosedBatch>? starts;
            lock (batch.Consumer.Sync)
            {
                batch.Consumer.Running--;
                starts = _PumpLocked(batch.Consumer);
            }

            _Start(starts);
            _Finished();
        }
    }

    private async ValueTask _PutBackAsync(
        ConsumerExecutorDescriptor descriptor,
        IReadOnlyList<MediumMessage> messages,
        TimeSpan delay
    )
    {
        foreach (var message in messages)
        {
            _ReleaseProbe(descriptor, message);
        }

        await _DeferAsync(messages, delay, descriptor).ConfigureAwait(false);
    }

    private async ValueTask _DeferAsync(
        IReadOnlyList<MediumMessage> messages,
        TimeSpan delay,
        ConsumerExecutorDescriptor descriptor
    )
    {
        try
        {
            // Not cancelled by the stop: a put-back cut off by shutdown would leave the rows waiting out their grace.
            using var bound = new CancellationTokenSource(_putBackBound, _backoffClock);
            _ = await _deferMany(messages, delay, bound.Token).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The rows stay stored either way: the retry pickup takes them once their grace runs out.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _logger.ConsumeBatchPutBackFailed(exception, messages.Count, descriptor.ResolvedConsumerIdentity);
        }
    }

    /// <summary>Gives back the half-open probe a message carried when it leaves without reaching the executor.</summary>
    private void _ReleaseProbe(ConsumerExecutorDescriptor descriptor, MediumMessage message)
    {
        _circuitBreaker?.ReleaseHalfOpenProbe(descriptor.CircuitBreakerKey, message.ProbeEpoch);
    }

    /// <summary>A batch's grouping: one consumer descriptor (consumer and message type) and one tenant.</summary>
    private readonly record struct GroupKey(ConsumerExecutorDescriptor Descriptor, string? TenantId);

    /// <summary>The buffer, open groups, closed batches, and slots of one consumer.</summary>
    private sealed class ConsumerBuffer
    {
        public ConsumerBuffer(int maxSize, TimeSpan maxWait, byte concurrency)
        {
            MaxSize = Math.Max(1, maxSize);
            MaxWait = maxWait;
            Concurrency = Math.Max(1, (int)concurrency);
            Capacity = MaxSize * Concurrency;
            Room = new SemaphoreSlim(Capacity, Capacity);
        }

        public Lock Sync { get; } = new();

        public int MaxSize { get; }

        public TimeSpan MaxWait { get; }

        public int Concurrency { get; }

        /// <summary>The most rows the buffer holds, open and closed batches together.</summary>
        public int Capacity { get; }

        public Dictionary<GroupKey, OpenGroup> Open { get; } = [];

        /// <summary>The closed batches waiting for a slot, by the arrival of their first row.</summary>
        public PriorityQueue<ClosedBatch, long> Ready { get; } = new();

        /// <summary>The batches handed to the executor and not finished.</summary>
        public int Running { get; set; }

        /// <summary>The rows in open groups and in closed batches waiting for a slot.</summary>
        public int Buffered { get; set; }

        public long NextSequence { get; set; }

        public long NextGeneration { get; set; }

        /// <summary>
        /// The room left in the buffer. Never disposed: a hand-over may still wait on it when the host stops, and it
        /// holds no handle unless its wait handle is read.
        /// </summary>
        public SemaphoreSlim Room { get; }
    }

    /// <summary>A batch still gathering rows.</summary>
    private sealed class OpenGroup(GroupKey key, long generation, long firstSequence)
    {
        public GroupKey Key { get; } = key;

        /// <summary>Tells this group from an earlier one of the same key, so a stale window cannot close it.</summary>
        public long Generation { get; } = generation;

        /// <summary>The arrival order of the group's first row, which orders it against the consumer's other batches.</summary>
        public long FirstSequence { get; } = firstSequence;

        public List<WaitingRow> Rows { get; } = [];

        public ITimer? Window { get; set; }
    }

    /// <summary>A batch that stopped gathering rows.</summary>
    private sealed class ClosedBatch(
        ConsumerBuffer consumer,
        GroupKey key,
        List<WaitingRow> rows,
        ConsumeBatchCompletion completion
    )
    {
        public ConsumerBuffer Consumer { get; } = consumer;

        public GroupKey Key { get; } = key;

        public List<WaitingRow> Rows { get; } = rows;

        public ConsumeBatchCompletion Completion { get; } = completion;
    }

    /// <summary>The state a group's window timer carries, so the timer holds no closure.</summary>
    private sealed class WindowElapsed(ConsumerBatcher batcher, ConsumerBuffer consumer, GroupKey key, long generation)
    {
        public void Fire() => batcher._OnWindowElapsed(consumer, key, generation);
    }
}
