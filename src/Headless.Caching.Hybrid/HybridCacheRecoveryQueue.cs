// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Headless.Caching;

/// <summary>
/// Bounded queue of pending L2/backplane operations used by <see cref="HybridCache"/> auto-recovery (design
/// reference: FusionCache's AutoRecoveryService, adapted). One pending operation per cache key with kind-aware
/// coalescing: a newer value op (set/remove) replaces any queued item, but an invalidation publish never
/// displaces a queued value op — the value op subsumes it because its successful replay publishes the key
/// invalidation itself. Any successful L2 write for a key clears its pending item, so a surviving item always
/// represents the latest local intent for that key.
/// </summary>
/// <remarks>
/// Scope covers single-key operations (factory/entry sets, scalar upserts, removes, and their invalidation
/// publishes) plus Family-2 tag/clear/remove marker bumps (<see cref="HybridCacheRecoveryKind.MarkerBump"/>, stored
/// under synthetic keys and replayed at their original timestamp via a raise-only durable write). Bulk, atomic
/// (increment/set-if), and set operations are not captured: their failure semantics are value-dependent and
/// replaying them later could double-apply effects.
/// </remarks>
internal sealed class HybridCacheRecoveryQueue : IAsyncDisposable, IDisposable
{
    private readonly HybridCacheOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, RecoveryItem> _items = new(StringComparer.Ordinal);
    private readonly Lock _admissionLock = new();
    private readonly Lock _lifecycleLock = new();
#pragma warning disable CA2213 // Fix makes the code worse: disposing _flushGate while FlushPreservingPendingAsync or ProcessAsync holds or awaits it throws ObjectDisposedException; SemaphoreSlim allocates no WaitHandle unless AvailableWaitHandle is read.
    private readonly SemaphoreSlim _flushGate = new(1, 1);
#pragma warning restore CA2213
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private readonly ITimer _timer;

    private long _writeSequence;
    private long _barrierUntilTicks;
    private int _processing;
    private int _isDisposed;
    private int _ctsDisposed;
    private RecoveryItem? _replaying;

    // Signals completion of the currently-gated recovery pass so DrainAsync can await it on disposal. Published by
    // _OnTimerTick only AFTER it wins the _processing gate (and owned by that pass alone), so a gate-blocked no-op
    // tick never overwrites a running pass's signal with an immediately-completed one — the hole that previously let
    // DrainAsync return while a real pass was still replaying to L2. RunContinuationsAsynchronously keeps the awaiting
    // DrainAsync off the thread that completes the source.
    private volatile TaskCompletionSource? _activeProcessTcs;

    public HybridCacheRecoveryQueue(HybridCacheOptions options, TimeProvider timeProvider, ILogger logger)
    {
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _disposeToken = _disposeCts.Token;

        // TimeProvider-driven timer so FakeTimeProvider tests can drive the loop deterministically.
        _timer = timeProvider.CreateTimer(
            static state => ((HybridCacheRecoveryQueue)state!)._OnTimerTick(),
            this,
            options.AutoRecoveryDelay,
            options.AutoRecoveryDelay
        );
    }

    /// <summary>Allocates a strictly increasing write generation to order overlapping single-key mutations.</summary>
    internal long NextWriteGeneration()
    {
        return Interlocked.Increment(ref _writeSequence);
    }

    /// <summary>Number of pending recovery items (test/diagnostic hook).</summary>
    internal int Count => _items.Count;

    /// <summary>Whether nothing is pending, without the lock that counting takes.</summary>
    internal bool IsEmpty => _items.IsEmpty;

    /// <summary>
    /// Whether a pending item exists for the given key. <see cref="HybridCache.HandleInvalidationAsync"/> uses
    /// it after the <see cref="OnIncomingInvalidation"/> conflict pass: a surviving item is local intent at
    /// least as new as the incoming message, so the message must not wipe the local L1 entry.
    /// </summary>
    internal bool Contains(string key)
    {
        return _items.ContainsKey(key);
    }

    /// <summary>Kind of the pending item for the given key, when one exists (test/diagnostic hook).</summary>
    internal HybridCacheRecoveryKind? GetKind(string key)
    {
        return _items.TryGetValue(key, out var item) ? item.Kind : null;
    }

    /// <summary>
    /// Default retention window for items without a natural expiry (removes, publishes, sets without TTL).
    /// </summary>
    internal TimeSpan DefaultRetention
    {
        get
        {
            var delayTicks = _options.AutoRecoveryDelay.Ticks;
            var maxRetries = _options.AutoRecoveryMaxRetries;
            return delayTicks > TimeSpan.MaxValue.Ticks / maxRetries
                ? TimeSpan.MaxValue
                : TimeSpan.FromTicks(delayTicks * maxRetries);
        }
    }

    /// <summary>
    /// Queues a pending operation for the key with kind-aware coalescing: a value op (set/remove) replaces any
    /// queued item (last intent wins), a publish refreshes a queued publish, but a publish never displaces a
    /// queued value op — the value op subsumes it because its successful replay publishes the key invalidation
    /// itself. On overflow the item with the earliest expiry (including the incoming one) is sacrificed to keep
    /// the items most likely to still matter when the dependency recovers.
    /// </summary>
    /// <param name="enqueuedAt">
    /// Overrides the item's intent timestamp (used by replay ordering and the incoming-invalidation conflict
    /// check). Residual publishes pass the original write time so a foreign write that raced between the
    /// original write and its replay still wins the conflict check.
    /// </param>
    /// <param name="writeGeneration">Orders single-key writes whose background outcomes can arrive out of order.</param>
    public void Enqueue(
        string key,
        HybridCacheRecoveryKind kind,
        DateTimeOffset expiresAt,
        Func<CancellationToken, ValueTask<HybridCacheRecoveryReplayOutcome>> replay,
        DateTimeOffset? enqueuedAt = null,
        long? writeGeneration = null,
        Func<CancellationToken, ValueTask<bool>>? isCurrent = null,
        Func<CancellationToken, ValueTask>? restoreToL1 = null
    )
    {
        var now = _timeProvider.GetUtcNow();

        if (expiresAt <= now)
        {
            return; // Nothing left to recover.
        }

        var item = new RecoveryItem(
            key,
            kind,
            enqueuedAt ?? now,
            expiresAt,
            replay,
            writeGeneration,
            isCurrent,
            restoreToL1
        );

        lock (_admissionLock)
        {
            if (_items.TryGetValue(key, out var existing))
            {
                if (existing.WriteGeneration > item.WriteGeneration)
                {
                    return;
                }

                // Marker bumps are raise-only by intent timestamp (EnqueuedAt): an out-of-order failure of an older
                // bump must never replace a queued newer (or same-timestamp) bump for the same marker key.
                if (
                    existing.Kind == HybridCacheRecoveryKind.MarkerBump
                    && kind == HybridCacheRecoveryKind.MarkerBump
                    && existing.EnqueuedAt >= item.EnqueuedAt
                )
                {
                    return;
                }

                // A queued value op must survive a publish for the same key: displacing it would lose the value
                // permanently while its replay already covers the invalidation. The one exception is the value
                // op currently being replayed — its L2 write has already landed, so a residual publish is the
                // correct remaining intent for the key.
                if (
                    kind == HybridCacheRecoveryKind.PublishInvalidation
                    && existing.Kind != HybridCacheRecoveryKind.PublishInvalidation
                    && !ReferenceEquals(existing, Volatile.Read(ref _replaying))
                )
                {
                    _logger.LogAutoRecoveryPublishSubsumed(key, existing.Kind);
                    return;
                }
            }
            else
            {
                while (_items.Count >= _options.AutoRecoveryMaxItems)
                {
                    var victim = _FindEarliestExpiry();

                    if (victim is null)
                    {
                        break;
                    }

                    if (victim.ExpiresAt < expiresAt)
                    {
                        if (_items.TryRemove(KeyValuePair.Create(victim.Key, victim)))
                        {
                            _logger.LogAutoRecoveryItemEvicted(victim.Key, victim.Kind);
                            break;
                        }

                        // Another thread concurrently removed the candidate victim; re-check capacity.
                        continue;
                    }

                    // Confirm the candidate is still live before rejecting the incoming item.
                    if (_items.TryGetValue(victim.Key, out var live) && ReferenceEquals(live, victim))
                    {
                        _logger.LogAutoRecoveryItemRejected(key, kind);
                        return;
                    }
                }
            }

            _items[key] = item;
        }

        _logger.LogAutoRecoveryItemQueued(key, kind);
    }

    /// <summary>
    /// Clears the pending item for a key after a successful L2 operation for that key when its
    /// <paramref name="writeGeneration"/> is at least as new as the queued item's generation: a late-succeeding
    /// background write from an older mutation must not drop a newer queued remove, expire, or set.
    /// </summary>
    public void OnSuccessfulL2Operation(string key, long? writeGeneration = null)
    {
        while (_items.TryGetValue(key, out var item))
        {
            if (
                writeGeneration.HasValue
                && item.WriteGeneration.HasValue
                && writeGeneration.Value < item.WriteGeneration.Value
            )
            {
                return;
            }

            if (_items.TryRemove(KeyValuePair.Create(key, item)))
            {
                _logger.LogAutoRecoveryItemSuperseded(key, item.Kind);
                return;
            }
        }
    }

    /// <summary>
    /// Clears pending items whose keys match <paramref name="prefix"/> after a successful L2 prefix removal,
    /// keeping any item with a strictly newer <paramref name="writeGeneration"/> and exempting synthetic marker bumps.
    /// </summary>
    public void OnSuccessfulL2PrefixOperation(string prefix, long? writeGeneration = null)
    {
        if (_items.IsEmpty)
        {
            return;
        }

        foreach (var pair in _items)
        {
            var item = pair.Value;

            if (
                item.Kind == HybridCacheRecoveryKind.MarkerBump
                || !pair.Key.StartsWith(prefix, StringComparison.Ordinal)
            )
            {
                continue;
            }

            if (
                writeGeneration.HasValue
                && item.WriteGeneration.HasValue
                && writeGeneration.Value < item.WriteGeneration.Value
            )
            {
                continue;
            }

            if (_items.TryRemove(pair))
            {
                _logger.LogAutoRecoveryItemSuperseded(pair.Key, item.Kind);
            }
        }
    }

    /// <summary>
    /// Clears a queued <see cref="HybridCacheRecoveryKind.MarkerBump"/> after a successful live marker write, but
    /// ONLY when this write's generation (<paramref name="writtenAt"/>) is at least as new as the queued bump's
    /// intent timestamp. Marker bumps of different generations for the same tag coalesce onto one synthetic key, and
    /// the durable write is raise-only — so an OLDER live write must not drop a queued NEWER bump (that would leave
    /// the shared marker behind the newer invalidation). Unlike the scalar path, where any success for a key means
    /// the latest value landed, marker generations are not interchangeable.
    /// </summary>
    public void OnSuccessfulMarkerBump(string key, DateTimeOffset writtenAt)
    {
        if (!_items.TryGetValue(key, out var item) || item.EnqueuedAt > writtenAt)
        {
            return;
        }

        // Remove only if the slot still holds the same item we inspected (a newer bump may have replaced it).
        if (_items.TryRemove(KeyValuePair.Create(key, item)))
        {
            _logger.LogAutoRecoveryItemSuperseded(key, item.Kind);
        }
    }

    /// <summary>
    /// Conflict check for incoming (foreign-instance) invalidations: a queued item older than the incoming
    /// message lost the race — another node wrote/invalidated the key after us, so replaying ours would
    /// resurrect stale data. A message without a timestamp is treated as newer (conservative drop). Tag
    /// invalidations are not matched because queued items are not indexed by tag.
    /// </summary>
    public void OnIncomingInvalidation(CacheInvalidationMessage message)
    {
        if (_items.IsEmpty)
        {
            return;
        }

        // A queued marker bump never resurrects stale data, so it is exempt from the conflict drop. This rests on two
        // invariants the caller (HybridCache._QueueMarkerRecovery / _BumpL2MarkerBestEffortAsync) must uphold:
        // (1) every MarkerBump replay uses a raise-only durable write (the ISeedableTagMarkerCache.Write* contract),
        // so replaying an old marker only re-asserts its generation and cannot lower a newer one; and (2) synthetic
        // marker keys (the "\0hybrid-marker:*" namespace) are never emitted as real cache keys in invalidation
        // messages, so they never match the key/prefix branches below.
        bool isConflicting(RecoveryItem item) =>
            item.Kind != HybridCacheRecoveryKind.MarkerBump
            && (message.Timestamp is null || item.EnqueuedAt < message.Timestamp.Value);

        if (message.FlushAll || message.Clear)
        {
            foreach (var pair in _items)
            {
                if (
                    isConflicting(pair.Value)
                    && (
                        message.FlushAll
                        || pair.Value.Kind
                            is HybridCacheRecoveryKind.SetEntry
                                or HybridCacheRecoveryKind.PublishInvalidation
                    )
                )
                {
                    _TryRemoveConflicting(pair);
                }
            }

            return;
        }

        if (!string.IsNullOrEmpty(message.Prefix))
        {
            foreach (var pair in _items)
            {
                if (pair.Key.StartsWith(message.Prefix, StringComparison.Ordinal) && isConflicting(pair.Value))
                {
                    _TryRemoveConflicting(pair);
                }
            }

            return;
        }

        if (message.Keys is { Length: > 0 })
        {
            foreach (var key in message.Keys)
            {
                if (_items.TryGetValue(key, out var item) && isConflicting(item))
                {
                    _TryRemoveConflicting(new(key, item));
                }
            }

            return;
        }

        if (
            !string.IsNullOrEmpty(message.Key)
            && _items.TryGetValue(message.Key, out var single)
            && isConflicting(single)
        )
        {
            _TryRemoveConflicting(new(message.Key, single));
        }
    }

    /// <summary>
    /// Runs one processing pass: skipped while behind the failure barrier, drops expired items, then replays
    /// pending items in dictionary-enumeration order. A replay failure increments that item's retry count (and
    /// drops it at the cap) and arms the barrier so the NEXT pass is delayed, but the current pass continues to
    /// the remaining items — a single poison item never starves the healthy ones behind it. Never throws
    /// (cancellation included).
    /// </summary>
    /// <remarks>
    /// Per-tick snapshot+sort (ToArray+OrderBy) is intentionally avoided: ConcurrentDictionary's lock-free
    /// removal paths in <see cref="OnIncomingInvalidation"/> and <see cref="OnSuccessfulL2Operation"/> make it
    /// impossible to keep a sorted side-structure consistent without adding broad locking around those paths.
    /// Convergence is timestamp-driven (each item carries its original EnqueuedAt), so per-pass replay order
    /// does not affect correctness — the last writer always wins regardless of which item in a multi-item queue
    /// is replayed first.
    /// </remarks>
    public async Task ProcessAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _processing, 1, 0) != 0)
        {
            return; // A previous pass is still running; the timer fires again next cadence.
        }

        try
        {
            await _ProcessCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _processing, 0);
        }
    }

    /// <summary>
    /// The replay pass body, WITHOUT the <see cref="_processing"/> gate. The caller MUST already hold the gate:
    /// <see cref="ProcessAsync"/> acquires it before delegating here, and the timer path acquires it in
    /// <see cref="_OnTimerTick"/> before publishing the drain signal — so a gate-blocked no-op tick never publishes
    /// an already-completed drain signal that would let disposal's <see cref="DrainAsync"/> return while a real pass
    /// is still replaying. Never throws (cancellation included).
    /// </summary>
    private async Task _ProcessCoreAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();

        if (now.UtcTicks < Volatile.Read(ref _barrierUntilTicks) || _items.IsEmpty)
        {
            return;
        }

        foreach (var pair in _items)
        {
            if (pair.Value.ExpiresAt <= now && _items.TryRemove(pair))
            {
                _logger.LogAutoRecoveryItemExpired(pair.Key, pair.Value.Kind);
            }
        }

        foreach (var pair in _items)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var item = pair.Value;

            // The enumerator reads one entry ahead, so it can hand out an item that a newer write dropped while the
            // replay before it was running. The replay cannot always tell: a newer write may leave nothing in L1.
            if (!_items.TryGetValue(pair.Key, out var current) || !ReferenceEquals(current, item))
            {
                continue;
            }

            HybridCacheRecoveryReplayOutcome outcome;

            try
            {
                if (item.IsCurrent is not null)
                {
                    bool stillCurrent;
                    var itemStillPresent = false;

                    // Serialize L1 staleness checks with FlushPreservingPendingAsync so a replay pass cannot observe
                    // the mid-flush empty L1 (or pre-update stamp box) and drop a preserved write as obsolete. The
                    // gate is released before item.Replay so it is never held across network I/O.
                    await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);

                    try
                    {
                        if (_items.TryGetValue(pair.Key, out var live) && ReferenceEquals(live, item))
                        {
                            itemStillPresent = true;
                            stillCurrent = await item.IsCurrent(cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            stillCurrent = false;
                        }
                    }
                    finally
                    {
                        _flushGate.Release();
                    }

                    if (!itemStillPresent)
                    {
                        continue;
                    }

                    if (!stillCurrent)
                    {
                        _items.TryRemove(pair);
                        _logger.LogAutoRecoveryItemObsolete(item.Key, item.Kind);
                        continue;
                    }
                }

                // Mark the in-flight item so a residual publish enqueued from inside its own replay (post-replay
                // publish failure) is allowed to replace it instead of being subsumed by it.
                Volatile.Write(ref _replaying, item);

                outcome = await item.Replay(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // Single pass at a time (the _processing gate), so the increment needs no interlock.
                item.RetryCount++;

                if (item.RetryCount >= _options.AutoRecoveryMaxRetries)
                {
                    if (_items.TryRemove(pair))
                    {
                        _logger.LogAutoRecoveryItemDroppedAfterRetries(exception, item.Key, item.Kind, item.RetryCount);
                    }
                }
                else
                {
                    _logger.LogAutoRecoveryReplayFailed(exception, item.Key, item.Kind, item.RetryCount);
                }

                // Arm the failure barrier so the NEXT pass is delayed (a sustained outage must not turn into a
                // retry storm), but keep processing the rest of THIS pass: a single poison/failing item must
                // not starve healthy items queued behind it. Convergence is timestamp-driven, so replaying the
                // remaining items now is safe regardless of order.
                Volatile.Write(
                    ref _barrierUntilTicks,
                    _timeProvider.GetUtcNow().SafeAdd(_options.AutoRecoveryDelay).UtcTicks
                );

                continue;
            }
            finally
            {
                Volatile.Write(ref _replaying, value: null);
            }

            // Conditional remove: a newer item (or this item's own residual publish) may have replaced this
            // one mid-replay; keep that one.
            _items.TryRemove(pair);

            if (outcome == HybridCacheRecoveryReplayOutcome.Replayed)
            {
                _logger.LogAutoRecoveryItemReplayed(item.Key, item.Kind);
            }
            else
            {
                _logger.LogAutoRecoveryItemObsolete(item.Key, item.Kind);
            }
        }
    }

    public void Dispose()
    {
        TaskCompletionSource? activePass;

        lock (_lifecycleLock)
        {
            if (_isDisposed != 0)
            {
                return;
            }

            _isDisposed = 1;
            activePass = _activeProcessTcs;
        }

        try
        {
            _disposeCts.Cancel();
        }
        finally
        {
            _timer.Dispose();
            _ScheduleCtsDisposal(activePass);
        }
    }

    public async ValueTask DisposeAsync()
    {
        TaskCompletionSource? activePass;

        lock (_lifecycleLock)
        {
            if (_isDisposed != 0)
            {
                return;
            }

            _isDisposed = 1;
            activePass = _activeProcessTcs;
        }

        try
        {
            try
            {
                await _disposeCts.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                await _timer.DisposeAsync().ConfigureAwait(false);
            }

            if (activePass is { Task.IsCompleted: false })
            {
                await activePass.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            _ScheduleCtsDisposal(activePass);
        }
    }

    private void _ScheduleCtsDisposal(TaskCompletionSource? activePass)
    {
        // Defer disposing _disposeCts while an in-flight recovery pass still holds _disposeToken so it never
        // observes ObjectDisposedException on shutdown.
        if (activePass is null || activePass.Task.IsCompleted)
        {
            _DisposeCtsOnce();
        }
        else
        {
            _ = activePass.Task.ContinueWith(
                static (_, state) => ((HybridCacheRecoveryQueue)state!)._DisposeCtsOnce(),
                this,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }
    }

    private void _DisposeCtsOnce()
    {
        if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
        {
            _disposeCts.Dispose();
        }
    }

    private void _OnTimerTick()
    {
        TaskCompletionSource completion;

        // Synchronize tick admission with Dispose/DisposeAsync so a tick cannot publish a new pass after disposal
        // begins, and disposal always sees any pass that started before _isDisposed was set.
        lock (_lifecycleLock)
        {
            if (_isDisposed != 0 || _items.IsEmpty)
            {
                return;
            }

            // Acquire the processing gate HERE, before publishing the drain signal. A tick that fires while a prior pass
            // still holds the gate must NOT overwrite _activeProcessTcs: doing so would replace the running pass's signal
            // with a fresh source that this no-op tick completes immediately, letting a concurrent DrainAsync (disposal)
            // observe a completed no-op and return while the real pass is still replaying to L2. The gated pass releases
            // _processing in _RunProcessPassAsync's finally.
            if (Interlocked.CompareExchange(ref _processing, 1, 0) != 0)
            {
                return; // A previous pass is still running and owns the current _activeProcessTcs; leave it in place.
            }

            // Publish the completion signal for the pass we just gated so a concurrent DrainAsync (disposal) can await it.
            // RunContinuationsAsynchronously keeps the awaiting DrainAsync off the thread that completes the source.
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeProcessTcs = completion;
        }

        // Fire-and-forget the gated pass. The wrapper runs the gateless core, logs any unexpected fault, releases the
        // _processing gate, and always signals completion so the drain cannot hang.
        _ = _RunProcessPassAsync(completion);
    }

    private async Task _RunProcessPassAsync(TaskCompletionSource completion)
    {
        try
        {
            // The gate was already acquired by _OnTimerTick, so run the gateless core directly — calling the public
            // ProcessAsync here would no-op on the gate this pass already owns.
            await _ProcessCoreAsync(_disposeToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // The pass is documented not to throw (e.g. from logger or TimeProvider); log the unexpected fault
            // rather than silently losing it as an unobserved task fault.
            _logger.LogAutoRecoveryProcessUnexpectedFault(exception);
        }
        finally
        {
            // Release the gate acquired in _OnTimerTick, then signal completion so a waiting DrainAsync returns.
            Volatile.Write(ref _processing, 0);
            completion.TrySetResult();
        }
    }

    /// <summary>
    /// Awaits any in-flight <see cref="ProcessAsync"/> task so that <see cref="HybridCache.DisposeAsync"/>
    /// does not return while recovery work is still outstanding. The active task runs with the internal
    /// dispose token which is cancelled before this is called, so it will complete promptly.
    /// </summary>
    internal async Task DrainAsync(CancellationToken cancellationToken)
    {
        var completion = _activeProcessTcs;

        if (completion?.Task.IsCompleted != false)
        {
            return;
        }

        try
        {
            // The source only ever completes successfully (the pass wrapper signals it in a finally and logs any
            // fault itself), so the await can only surface caller cancellation.
            await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Drain timed out or was cancelled — acceptable during shutdown.
        }
    }

    private RecoveryItem? _FindEarliestExpiry()
    {
        // Only invoked on queue-full overflow under _admissionLock; scanning the bounded dictionary directly avoids
        // maintaining a cached minimum pointer that can go stale across overwrites and concurrent lock-free removals.
        RecoveryItem? earliest = null;

        foreach (var item in _items.Values)
        {
            if (earliest is null || item.ExpiresAt < earliest.ExpiresAt)
            {
                earliest = item;
            }
        }

        return earliest;
    }

    private void _TryRemoveConflicting(KeyValuePair<string, RecoveryItem> pair)
    {
        if (_items.TryRemove(pair))
        {
            _logger.LogAutoRecoveryItemConflicted(pair.Key, pair.Value.Kind);
        }
    }

    /// <summary>
    /// Runs <paramref name="flushL1"/> while preserving L1 entries of pending value writes that were still current
    /// before the flush (a backplane subscription-gap flush or an older peer <c>FlushAll</c>), dropping items that
    /// were already obsolete and skipping any item superseded or removed concurrently during the flush.
    /// </summary>
    internal async ValueTask FlushPreservingPendingAsync(
        Func<CancellationToken, ValueTask> flushL1,
        CancellationToken cancellationToken
    )
    {
        if (Volatile.Read(ref _isDisposed) != 0)
        {
            return;
        }

        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var survivors = new List<RecoveryItem>();

            foreach (var pair in _items)
            {
                var item = pair.Value;

                if (item.RestoreToL1 is null)
                {
                    continue;
                }

                if (item.IsCurrent is not null && !await item.IsCurrent(cancellationToken).ConfigureAwait(false))
                {
                    if (_items.TryRemove(pair))
                    {
                        _logger.LogAutoRecoveryItemObsolete(item.Key, item.Kind);
                    }

                    continue;
                }

                survivors.Add(item);
            }

            await flushL1(cancellationToken).ConfigureAwait(false);

            foreach (var item in survivors)
            {
                if (!_items.TryGetValue(item.Key, out var current) || !ReferenceEquals(current, item))
                {
                    continue;
                }

                await item.RestoreToL1!(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private sealed class RecoveryItem(
        string key,
        HybridCacheRecoveryKind kind,
        DateTimeOffset enqueuedAt,
        DateTimeOffset expiresAt,
        Func<CancellationToken, ValueTask<HybridCacheRecoveryReplayOutcome>> replay,
        long? writeGeneration,
        Func<CancellationToken, ValueTask<bool>>? isCurrent,
        Func<CancellationToken, ValueTask>? restoreToL1
    )
    {
        public string Key { get; } = key;

        public HybridCacheRecoveryKind Kind { get; } = kind;

        public DateTimeOffset EnqueuedAt { get; } = enqueuedAt;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public long? WriteGeneration { get; } = writeGeneration;

        public Func<CancellationToken, ValueTask<HybridCacheRecoveryReplayOutcome>> Replay { get; } = replay;

        public Func<CancellationToken, ValueTask<bool>>? IsCurrent { get; } = isCurrent;

        public Func<CancellationToken, ValueTask>? RestoreToL1 { get; } = restoreToL1;

        public int RetryCount { get; set; }
    }
}

/// <summary>Kind of pending operation tracked by <see cref="HybridCacheRecoveryQueue"/>.</summary>
internal enum HybridCacheRecoveryKind
{
    SetEntry,
    Remove,
    Expire,
    PublishInvalidation,

    /// <summary>
    /// A Family-2 tag/clear/remove generation marker bump (logical RemoveByTag/Clear/Flush). Stored under a
    /// synthetic key; replay re-asserts the marker at its original timestamp (raise-only durable write) and
    /// re-broadcasts. Exempt from <see cref="HybridCacheRecoveryQueue.OnIncomingInvalidation"/> conflict drops —
    /// raise-only markers are idempotent and never resurrect stale data.
    /// </summary>
    MarkerBump,
}

/// <summary>Outcome of replaying a queued recovery item.</summary>
internal enum HybridCacheRecoveryReplayOutcome
{
    /// <summary>The pending operation was replayed against the recovered dependency.</summary>
    Replayed,

    /// <summary>The pending operation no longer applies (e.g. the L1 entry changed) and was dropped.</summary>
    Obsolete,
}

internal static partial class HybridCacheRecoveryQueueLoggerExtensions
{
    [LoggerMessage(
        EventId = 101,
        EventName = "AutoRecoveryItemQueued",
        Level = LogLevel.Warning,
        Message = "Auto-recovery queued a pending {Kind} for key {Key}; the hybrid cache is in degraded mode until the dependency recovers"
    )]
    internal static partial void LogAutoRecoveryItemQueued(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 102,
        EventName = "AutoRecoveryItemReplayed",
        Level = LogLevel.Information,
        Message = "Auto-recovery replayed the pending {Kind} for key {Key}"
    )]
    internal static partial void LogAutoRecoveryItemReplayed(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 103,
        EventName = "AutoRecoveryItemObsolete",
        Level = LogLevel.Debug,
        Message = "Auto-recovery dropped the pending {Kind} for key {Key}: the local entry changed, the queued operation is obsolete"
    )]
    internal static partial void LogAutoRecoveryItemObsolete(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 104,
        EventName = "AutoRecoveryItemDroppedAfterRetries",
        Level = LogLevel.Warning,
        Message = "Auto-recovery dropped the pending {Kind} for key {Key} after {RetryCount} failed replay attempts"
    )]
    internal static partial void LogAutoRecoveryItemDroppedAfterRetries(
        this ILogger logger,
        Exception exception,
        string key,
        HybridCacheRecoveryKind kind,
        int retryCount
    );

    [LoggerMessage(
        EventId = 105,
        EventName = "AutoRecoveryItemExpired",
        Level = LogLevel.Warning,
        Message = "Auto-recovery dropped the pending {Kind} for key {Key}: the item expired before the dependency recovered"
    )]
    internal static partial void LogAutoRecoveryItemExpired(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 106,
        EventName = "AutoRecoveryItemEvicted",
        Level = LogLevel.Warning,
        Message = "Auto-recovery evicted the earliest-expiring pending {Kind} for key {Key} to admit a newer item (queue full)"
    )]
    internal static partial void LogAutoRecoveryItemEvicted(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 107,
        EventName = "AutoRecoveryItemRejected",
        Level = LogLevel.Warning,
        Message = "Auto-recovery rejected a pending {Kind} for key {Key}: the queue is full and the item expires before every queued item"
    )]
    internal static partial void LogAutoRecoveryItemRejected(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 108,
        EventName = "AutoRecoveryReplayFailed",
        Level = LogLevel.Warning,
        Message = "Auto-recovery replay of the pending {Kind} for key {Key} failed (attempt {RetryCount}); barrier armed before the next pass"
    )]
    internal static partial void LogAutoRecoveryReplayFailed(
        this ILogger logger,
        Exception exception,
        string key,
        HybridCacheRecoveryKind kind,
        int retryCount
    );

    [LoggerMessage(
        EventId = 109,
        EventName = "AutoRecoveryItemSuperseded",
        Level = LogLevel.Debug,
        Message = "Auto-recovery dropped the pending {Kind} for key {Key}: a newer L2 operation for the key succeeded"
    )]
    internal static partial void LogAutoRecoveryItemSuperseded(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 110,
        EventName = "AutoRecoveryItemConflicted",
        Level = LogLevel.Debug,
        Message = "Auto-recovery dropped the pending {Kind} for key {Key}: a newer invalidation from another instance won the race"
    )]
    internal static partial void LogAutoRecoveryItemConflicted(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 111,
        EventName = "AutoRecoveryPublishSubsumed",
        Level = LogLevel.Debug,
        Message = "Auto-recovery dropped an incoming pending PublishInvalidation for key {Key}: the queued {Kind} subsumes it (a successful value-op replay publishes the key invalidation itself)"
    )]
    internal static partial void LogAutoRecoveryPublishSubsumed(
        this ILogger logger,
        string key,
        HybridCacheRecoveryKind kind
    );

    [LoggerMessage(
        EventId = 112,
        EventName = "AutoRecoveryProcessUnexpectedFault",
        Level = LogLevel.Error,
        Message = "Auto-recovery background processing faulted unexpectedly; the recovery loop will resume on the next timer tick"
    )]
    internal static partial void LogAutoRecoveryProcessUnexpectedFault(this ILogger logger, Exception exception);
}
