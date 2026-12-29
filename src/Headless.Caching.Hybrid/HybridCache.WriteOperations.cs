// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;

namespace Headless.Caching;

public sealed partial class HybridCache
{
    // A value write honors the caller's token until L2 has answered. From then on L2 holds the change, and this node
    // and the peers must stop serving what it replaced, so the L1 step and the publish run under CancellationToken.None
    // and the caller gets the normal result. Tag, clear, and flush change L2 last, so they keep the token to the end.

    #region ICache - Update Operations

    /// <inheritdoc />
    public async ValueTask<bool> UpsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return false;
        }

        _logger.LogSettingKey(key, expiration);

        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        // Background path: write L1 synchronously and detach the L2 write + publish. The caller's result no
        // longer reflects the L2 response, so we optimistically populate L1 (the additive write succeeded
        // locally) and return true. Capture every value the detached lambda needs before returning so it never
        // races disposal. A failed background write routes to recovery (when enabled) or is logged and swallowed.
        if (cacheOptions.AllowBackgroundDistributedCacheOperations)
        {
            var localExpiration = _GetLocalExpiration(expiration);
            var writtenAt = _timeProvider.GetUtcNow();
            var recovery = await _WriteLocalScalarAsync(key, value, localExpiration, cancellationToken, writeGeneration)
                .ConfigureAwait(false);

            _RunDetached(
                () => _BackgroundScalarUpsertAsync(key, value, expiration, recovery, writeGeneration, writtenAt),
                key
            );

            _coordinator.EventsHub.OnSet(key);

            return true;
        }

        bool updated;
        // Set when the degraded path must queue the L2 write for replay. The queueing is deferred until after the
        // L1 write below so the captured physical stamp reflects the entry this upsert actually committed.
        var queueScalarRecovery = false;

        if (!_IsDistributedCacheCircuitClosed())
        {
            // Circuit open: skip L2 but queue the write for replay (when recovery is on) so the value still reaches
            // L2/peers once it recovers — mirrors the background path's circuit-open branch in _BackgroundScalarUpsertAsync.
            updated = true;
            queueScalarRecovery = RecoveryQueue is not null;
        }
        else
        {
            try
            {
                updated = await l2Cache.UpsertAsync(key, value, expiration, cancellationToken).ConfigureAwait(false);
                RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);
            }
            catch (Exception exception)
                when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                _OpenDistributedCacheCircuit(exception, key);
                _logger.LogFailedToWriteToL2Cache(exception, key);

                if (RecoveryQueue is null && cacheOptions.DistributedCacheCircuitBreakerDuration <= TimeSpan.Zero)
                {
                    // Unknown outcome on L2: wipe L1 before rethrowing so this node does not serve stale data.
                    await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                // Degraded mode: with recovery on, queue the L2 write; with only the circuit breaker on, avoid
                // amplifying an unhealthy L2 and let the caller succeed against L1 for this additive write.
                queueScalarRecovery = RecoveryQueue is not null;

                updated = true;
            }
        }

        if (updated)
        {
            var localExpiration = _GetLocalExpiration(expiration);

            if (queueScalarRecovery)
            {
                await _recoveryFlushGate!.WaitAsync(CancellationToken.None).ConfigureAwait(false);

                try
                {
                    var recovery = await _WriteLocalScalarAsync(
                            key,
                            value,
                            localExpiration,
                            CancellationToken.None,
                            writeGeneration
                        )
                        .ConfigureAwait(false);
                    await _QueueScalarUpsertRecoveryAsync(key, value, expiration, recovery, holdsFlushGate: true)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _recoveryFlushGate.Release();
                }
            }
            else
            {
                await _L1For(key)
                    .UpsertAsync(key, value, localExpiration, CancellationToken.None)
                    .ConfigureAwait(false);
            }
        }
        else
        {
            // Remove from local cache when upsert fails
            await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);
        }

        await _PublishInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                CancellationToken.None,
                queueOnFailure: true,
                writeGeneration: writeGeneration
            )
            .ConfigureAwait(false);

        if (updated)
        {
            _coordinator.EventsHub.OnSet(key);
        }

        return updated;
    }

    /// <summary>
    /// The detached L2 tail of a scalar <see cref="UpsertAsync{T}"/> when background distributed operations are
    /// enabled. Runs with <see cref="CancellationToken.None"/>: the caller's token is gone once it returned, and
    /// cancelling a fire-and-forget L2 write would only abandon it. On L2 failure it routes to auto-recovery when
    /// enabled, otherwise logs and swallows (best-effort — the caller already succeeded against L1).
    /// </summary>
    private async Task _BackgroundScalarUpsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        ScalarUpsertSnapshot? recovery,
        long? writeGeneration,
        DateTimeOffset writtenAt
    )
    {
        if (!_IsDistributedCacheCircuitClosed())
        {
            await _QueueScalarUpsertRecoveryAsync(key, value, expiration, recovery).ConfigureAwait(false);
        }
        else
        {
            try
            {
                await l2Cache.UpsertAsync(key, value, expiration, CancellationToken.None).ConfigureAwait(false);
                RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);
            }
            catch (Exception exception)
                when (!FactoryCacheCoordinator.IsCallerCancellation(exception, CancellationToken.None))
            {
                _OpenDistributedCacheCircuit(exception, key);
                _logger.LogFailedToWriteToL2Cache(exception, key);

                await _QueueScalarUpsertRecoveryAsync(key, value, expiration, recovery).ConfigureAwait(false);

                // Auto-recovery off: best-effort, swallow. The caller already returned success (fire-and-forget).
            }
        }

        await _PublishInvalidationAsync(
                new CacheInvalidationMessage
                {
                    InstanceId = _instanceId,
                    Key = key,
                    Timestamp = recovery?.WrittenAt ?? writtenAt,
                },
                CancellationToken.None,
                queueOnFailure: true,
                writeGeneration: writeGeneration
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The detached L2 tail of a bulk <see cref="UpsertAllAsync{T}"/> when background distributed operations are
    /// enabled. Bulk ops are not captured by auto-recovery (issue #440), so an L2 failure here is best-effort:
    /// logged and swallowed. The publish runs regardless so peers still drop their stale L1 entries.
    /// </summary>
    private async Task _BackgroundBulkUpsertAsync<T>(
        Dictionary<string, T> snapshot,
        string[] keys,
        TimeSpan? expiration,
        long? writeGeneration
    )
    {
        if (_IsDistributedCacheCircuitClosed())
        {
            try
            {
                var setCount = await l2Cache
                    .UpsertAllAsync(snapshot, expiration, CancellationToken.None)
                    .ConfigureAwait(false);

                if (setCount == snapshot.Count && RecoveryQueue is not null)
                {
                    foreach (var key in keys)
                    {
                        RecoveryQueue.OnSuccessfulL2Operation(key, writeGeneration);
                    }
                }
            }
            catch (Exception exception)
                when (!FactoryCacheCoordinator.IsCallerCancellation(exception, CancellationToken.None))
            {
                if (keys.Length > 0)
                {
                    _OpenDistributedCacheCircuit(exception, keys[0]);
                }

                _logger.LogFailedBulkL2CacheOperation(exception, snapshot.Count);
            }
        }

        await _PublishInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = _instanceId, Keys = keys },
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<bool> UpsertEntryAsync<T>(
        string key,
        T? value,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // The hybrid store write fans out to L2 then L1 with the full per-entry metadata (tags included) and
        // publishes the key invalidation itself: every value-write through the composite store broadcasts.
        await this.UpsertEntryAsync(key, value, options, _timeProvider, cancellationToken).ConfigureAwait(false);

        // Set is reported only when an entry was actually retained in at least one tier — not an immediate-expiry
        // eviction (non-positive Duration) nor a write that skips both tiers (a valid tier-control combination that
        // writes nothing). The composite store's success result does not distinguish a skip-both no-op from a real
        // write, so gate on the semantics here rather than on the store result.
        var wroteAtLeastOneTier = !(options.SkipMemoryCacheWrite && options.SkipDistributedCacheWrite);
        if (options.Duration > TimeSpan.Zero && wroteAtLeastOneTier)
        {
            _coordinator.EventsHub.OnSet(key);
        }

        return true;
    }

    /// <inheritdoc />
    public async ValueTask<int> UpsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(value);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (value.Count == 0)
        {
            return 0;
        }

        _logger.LogSettingKeys(value.Keys, expiration);

        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        // Background path: write L1 synchronously and detach the L2 bulk write + publish. The caller no longer
        // depends on the L2 outcome, so we optimistically populate L1 with every entry and report the full count.
        // Bulk ops are not captured by auto-recovery (issue #440), so a failed background bulk write is purely
        // best-effort: logged and swallowed. Snapshot the dictionary and key array before detaching so the
        // background lambda owns immutable state and never observes a caller-side mutation.
        if (cacheOptions.AllowBackgroundDistributedCacheOperations)
        {
            var snapshot = new Dictionary<string, T>(value, StringComparer.Ordinal);
            var keys = snapshot.Keys.ToArray();
            var localExpiration = _GetLocalExpiration(expiration);
            // L1 checks the token between entries. Stopping there would leave this node with entries that never reach
            // L2, because the L2 write below would not start.
            await _L1ForAll().UpsertAllAsync(snapshot, localExpiration, CancellationToken.None).ConfigureAwait(false);

            _RunDetached(
                () => _BackgroundBulkUpsertAsync(snapshot, keys, expiration, writeGeneration),
                keys.Length > 0 ? keys[0] : ""
            );

            var backgroundHub = _coordinator.EventsHub;
            if (backgroundHub.HasSetSubscribers)
            {
                foreach (var writtenKey in keys)
                {
                    backgroundHub.OnSet(writtenKey);
                }
            }

            return snapshot.Count;
        }

        int setCount;

        if (!_IsDistributedCacheCircuitClosed())
        {
            setCount = value.Count;
        }
        else
        {
            try
            {
                setCount = await l2Cache.UpsertAllAsync(value, expiration, cancellationToken).ConfigureAwait(false);

                if (setCount == value.Count && RecoveryQueue is not null)
                {
                    foreach (var key in value.Keys)
                    {
                        RecoveryQueue.OnSuccessfulL2Operation(key, writeGeneration);
                    }
                }
            }
            catch (Exception exception)
                when (FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                // L2 may have written some keys before stopping (for example across Redis Cluster hash slots).
                await _L1ForAll().RemoveAllAsync(value.Keys, CancellationToken.None).ConfigureAwait(false);
                await _PublishUnfinishedBulkAsync(
                        new CacheInvalidationMessage { InstanceId = _instanceId, Keys = [.. value.Keys] }
                    )
                    .ConfigureAwait(false);

                throw;
            }
            catch (Exception exception)
            {
                _OpenDistributedCacheCircuit(exception, value.Keys.First());
                _logger.LogFailedBulkL2CacheOperation(exception, value.Count);

                if (cacheOptions.DistributedCacheCircuitBreakerDuration > TimeSpan.Zero)
                {
                    setCount = value.Count;
                }
                else
                {
                    await _L1ForAll().RemoveAllAsync(value.Keys, CancellationToken.None).ConfigureAwait(false);
                    await _PublishUnfinishedBulkAsync(
                            new CacheInvalidationMessage { InstanceId = _instanceId, Keys = [.. value.Keys] }
                        )
                        .ConfigureAwait(false);

                    throw;
                }
            }
        }

        if (setCount == value.Count)
        {
            var localExpiration = _GetLocalExpiration(expiration);
            await _L1ForAll().UpsertAllAsync(value, localExpiration, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            // Remove all keys from local cache when set fails or partially succeeds
            await _L1ForAll().RemoveAllAsync(value.Keys, CancellationToken.None).ConfigureAwait(false);
        }

        await _PublishInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = _instanceId, Keys = [.. value.Keys] },
                CancellationToken.None
            )
            .ConfigureAwait(false);

        // Fire a keyed Set only for a fully-successful write; on partial/failed L2 the keys were removed from L1.
        var hub = _coordinator.EventsHub;
        if (setCount == value.Count && hub.HasSetSubscribers)
        {
            foreach (var writtenKey in value.Keys)
            {
                hub.OnSet(writtenKey);
            }
        }

        return setCount;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryInsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        _logger.LogAddingKeyToLocalCache(key, expiration);

        if (!_IsDistributedCacheCircuitClosed())
        {
            return false;
        }

        var writeGeneration = RecoveryQueue?.NextWriteGeneration();
        bool added;

        try
        {
            added = await l2Cache.TryInsertAsync(key, value, expiration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
            when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken)
                && (RecoveryQueue is not null || cacheOptions.DistributedCacheCircuitBreakerDuration > TimeSpan.Zero)
            )
        {
            _OpenDistributedCacheCircuit(exception, key);
            _logger.LogFailedToWriteToL2Cache(exception, key);
            return false;
        }

        if (added)
        {
            RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);

            var localExpiration = _GetLocalExpiration(expiration);
            await _L1For(key).UpsertAsync(key, value, localExpiration, CancellationToken.None).ConfigureAwait(false);

            // An absent L2 entry does not prove every peer's L1 is empty: L2 can lose the key to eviction, a manual
            // delete, or a logical clear while a peer still serves its local copy, so peers drop it like any write.
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                    CancellationToken.None,
                    queueOnFailure: true,
                    writeGeneration: writeGeneration
                )
                .ConfigureAwait(false);
        }

        return added;
    }

    /// <inheritdoc />
    public async ValueTask<int> TryInsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(value);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (value.Count == 0)
        {
            return 0;
        }

        _logger.LogSettingKeys(value.Keys, expiration);

        if (!_IsDistributedCacheCircuitClosed())
        {
            return 0;
        }

        var insertedCount = 0;
        var bulkValues = value;

        // Pending recovery keys need per-key insert outcomes: a bulk partial count cannot tell whether a pending key
        // was inserted (superseding its queued item) or rejected because L2 already held it (where its queued item
        // and L1 entry must stay intact).
        if (RecoveryQueue is { IsEmpty: false } queue)
        {
            List<KeyValuePair<string, T>>? pending = null;
            HashSet<string>? pendingKeys = null;

            foreach (var pair in value)
            {
                if (queue.Contains(pair.Key))
                {
                    pending ??= [];
                    pendingKeys ??= [with(StringComparer.Ordinal)];
                    pending.Add(pair);
                    pendingKeys.Add(pair.Key);
                }
            }

            if (pending is not null)
            {
                Dictionary<string, T>? remaining = null;

                if (pending.Count < value.Count)
                {
                    remaining = new Dictionary<string, T>(value.Count - pending.Count, StringComparer.Ordinal);

                    foreach (var pair in value)
                    {
                        if (!pendingKeys!.Contains(pair.Key))
                        {
                            remaining[pair.Key] = pair.Value;
                        }
                    }
                }

                foreach (var pair in pending)
                {
                    if (await TryInsertAsync(pair.Key, pair.Value, expiration, cancellationToken).ConfigureAwait(false))
                    {
                        insertedCount++;
                    }
                }

                if (remaining is null || remaining.Count == 0 || !_IsDistributedCacheCircuitClosed())
                {
                    return insertedCount;
                }

                bulkValues = remaining;
            }
        }

        var writeGeneration = RecoveryQueue?.NextWriteGeneration();
        int bulkInsertedCount;

        try
        {
            bulkInsertedCount = await l2Cache
                .TryInsertAllAsync(bulkValues, expiration, cancellationToken)
                .ConfigureAwait(false);

            if (bulkInsertedCount == bulkValues.Count && RecoveryQueue is not null)
            {
                foreach (var key in bulkValues.Keys)
                {
                    RecoveryQueue.OnSuccessfulL2Operation(key, writeGeneration);
                }
            }
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested)
        {
            if (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                _OpenDistributedCacheCircuit(exception, bulkValues.Keys.First());
                _logger.LogFailedBulkL2CacheOperation(exception, bulkValues.Count);
            }

            // L2 inserts in more than one step, so it may have stored some of the keys before it stopped.
            await _L1ForAll().RemoveAllAsync(bulkValues.Keys, CancellationToken.None).ConfigureAwait(false);
            await _PublishUnfinishedBulkAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Keys = [.. bulkValues.Keys] }
                )
                .ConfigureAwait(false);

            throw;
        }
        catch (Exception exception)
            when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken)
                && (RecoveryQueue is not null || cacheOptions.DistributedCacheCircuitBreakerDuration > TimeSpan.Zero)
            )
        {
            _OpenDistributedCacheCircuit(exception, bulkValues.Keys.First());
            _logger.LogFailedBulkL2CacheOperation(exception, bulkValues.Count);
            return insertedCount;
        }

        if (bulkInsertedCount == bulkValues.Count)
        {
            var localExpiration = _GetLocalExpiration(expiration);
            await _L1ForAll().UpsertAllAsync(bulkValues, localExpiration, CancellationToken.None).ConfigureAwait(false);
        }
        else if (bulkInsertedCount > 0)
        {
            // Partial insert: the aggregate count does not identify which subset won in L2, so drop all keys from
            // L1 to avoid serving a rejected value for an existing key or a stale copy for an inserted key.
            await _L1ForAll().RemoveAllAsync(bulkValues.Keys, CancellationToken.None).ConfigureAwait(false);
        }

        if (bulkInsertedCount > 0)
        {
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Keys = [.. bulkValues.Keys] },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        return insertedCount + bulkInsertedCount;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryReplaceAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_IsDistributedCacheCircuitClosed())
        {
            await _L1For(key).RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return false;
        }

        var writeGeneration = RecoveryQueue?.NextWriteGeneration();
        bool replaced;

        try
        {
            replaced = await l2Cache.TryReplaceAsync(key, value, expiration, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
        {
            _OpenDistributedCacheCircuit(exception, key);
            _logger.LogFailedToWriteToL2Cache(exception, key);
            await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);

            if (RecoveryQueue is not null || cacheOptions.DistributedCacheCircuitBreakerDuration > TimeSpan.Zero)
            {
                return false;
            }

            throw;
        }

        if (replaced)
        {
            RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);

            var localExpiration = _GetLocalExpiration(expiration);
            await _L1For(key).UpsertAsync(key, value, localExpiration, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            // Remove from local cache when replace fails
            await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);
        }

        await _PublishInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                CancellationToken.None,
                queueOnFailure: replaced,
                writeGeneration: writeGeneration
            )
            .ConfigureAwait(false);

        return replaced;
    }

    /// <inheritdoc />
    public async ValueTask<bool> TryReplaceIfEqualAsync<T>(
        string key,
        T? expected,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        // CAS / non-replay-safe: never queue recovery — the compare-and-set outcome can't be safely replayed
        // later. Wipe L1 so this node stops serving a value whose L2 state is now unknown (the CAS may have
        // landed before the failure), mirroring RemoveIfEqualAsync.
        var replaced = await _RunL2WriteWithBreakerGuardAsync(
                key,
                ct => l2Cache.TryReplaceIfEqualAsync(key, expected, value, expiration, ct),
                async ct => await _L1For(key).RemoveAsync(key, ct).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (replaced)
        {
            RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);
        }

        // L2 can commit another write before this CAS returns. Drop the local value and advance its generation
        // so an older in-flight read cannot refill it. The next read takes the current value and TTL from L2.
        await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);

        await _PublishInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                CancellationToken.None,
                queueOnFailure: replaced,
                writeGeneration: writeGeneration
            )
            .ConfigureAwait(false);

        return replaced;
    }

    /// <inheritdoc />
    public ValueTask<double> IncrementAsync(
        string key,
        double amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(amount), "The increment amount must be a finite number.", nameof(amount));
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            return _RemoveAndReturn(key, 0d, cancellationToken);
        }

        return _RunNumericL2AndSyncL1Async(
            key,
            ct => l2Cache.IncrementAsync(key, amount, expiration, ct),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public ValueTask<long> IncrementAsync(
        string key,
        long amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            return _RemoveAndReturn(key, 0L, cancellationToken);
        }

        return _RunNumericL2AndSyncL1Async(
            key,
            ct => l2Cache.IncrementAsync(key, amount, expiration, ct),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public ValueTask<double> SetIfHigherAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(value), "The value must be a finite number.", nameof(value));
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            return _RemoveAndReturn(key, 0d, cancellationToken);
        }

        return _RunNumericL2AndSyncL1Async(
            key,
            ct => l2Cache.SetIfHigherAsync(key, value, expiration, ct),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public ValueTask<long> SetIfHigherAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            return _RemoveAndReturn(key, 0L, cancellationToken);
        }

        return _RunNumericL2AndSyncL1Async(
            key,
            ct => l2Cache.SetIfHigherAsync(key, value, expiration, ct),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public ValueTask<double> SetIfLowerAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(value), "The value must be a finite number.", nameof(value));
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            return _RemoveAndReturn(key, 0d, cancellationToken);
        }

        return _RunNumericL2AndSyncL1Async(
            key,
            ct => l2Cache.SetIfLowerAsync(key, value, expiration, ct),
            cancellationToken
        );
    }

    /// <inheritdoc />
    public ValueTask<long> SetIfLowerAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            return _RemoveAndReturn(key, 0L, cancellationToken);
        }

        return _RunNumericL2AndSyncL1Async(
            key,
            ct => l2Cache.SetIfLowerAsync(key, value, expiration, ct),
            cancellationToken
        );
    }

    /// <summary>
    /// Removes the key and immediately returns <paramref name="zeroValue"/>; shared early-exit path for
    /// numeric operations whose expiration has already elapsed.
    /// </summary>
    private async ValueTask<TResult> _RemoveAndReturn<TResult>(
        string key,
        TResult zeroValue,
        CancellationToken cancellationToken
    )
    {
        await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
        return zeroValue;
    }

    /// <summary>
    /// Executes a numeric L2 operation, drops the key from L1, and publishes a key invalidation. Shared by
    /// <see cref="IncrementAsync(string,double,TimeSpan?,CancellationToken)"/>,
    /// <see cref="SetIfHigherAsync(string,double,TimeSpan?,CancellationToken)"/>,
    /// <see cref="SetIfLowerAsync(string,double,TimeSpan?,CancellationToken)"/>, and their <see langword="long"/> overloads.
    /// </summary>
    /// <typeparam name="TResult">Return type of the L2 operation (e.g. <see langword="double"/> or <see langword="long"/>).</typeparam>
    private async ValueTask<TResult> _RunNumericL2AndSyncL1Async<TResult>(
        string key,
        Func<CancellationToken, ValueTask<TResult>> l2Op,
        CancellationToken cancellationToken
    )
    {
        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        // CAS / non-replay-safe numeric op: never queue recovery — the computed result can't be safely replayed
        // later. Wipe L1 so this node stops serving a numeric value whose L2 state is now unknown (the op may
        // have landed before the failure); the next read re-seeds from L2.
        var result = await _RunL2WriteWithBreakerGuardAsync(
                key,
                l2Op,
                async ct => await _L1For(key).RemoveAsync(key, ct).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        // An older queued remove or expire must not replay and delete the newly committed numeric value in L2.
        RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);

        // Drop the local copy instead of writing this op's result into it. Two concurrent ops finish in either order,
        // so writing each result would let the earlier total (5) land after the later one (6) and stay in L1; the
        // result also carries no TTL, so an increment with no expiration would give L1 a lifetime L2 does not have.
        // The next read fills L1 from L2, which holds the latest total and its real expiry.
        await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);

        await _PublishInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                CancellationToken.None,
                queueOnFailure: true,
                writeGeneration: writeGeneration
            )
            .ConfigureAwait(false);

        return result;
    }

    /// <summary>
    /// Runs a non-replay-safe L2 write under the distributed-cache breaker guard. On a guarded failure it trips
    /// the circuit so concurrent callers stop hammering a down L2, logs the failure, wipes the affected L1 state
    /// (the write may have landed before the failure, so the L2 state is unknown), and rethrows. Recovery is
    /// never queued — the callers' CAS/delta outcomes can't be safely replayed later. Caller cancellation, and
    /// failures when neither auto-recovery nor the circuit breaker is configured, propagate untouched (the
    /// exception filter does not match).
    /// </summary>
    /// <param name="circuitKey">The key used to trip the circuit and stamp the failure log entry.</param>
    /// <param name="l2Op">The non-replay-safe L2 write to execute.</param>
    /// <param name="wipeL1OnFailure">
    /// Wipes the L1 state affected by the failed write; runs with <see cref="CancellationToken.None"/> so the
    /// cleanup completes even when the caller is cancelling.
    /// </param>
    private async ValueTask<TResult> _RunL2WriteWithBreakerGuardAsync<TResult>(
        string circuitKey,
        Func<CancellationToken, ValueTask<TResult>> l2Op,
        Func<CancellationToken, ValueTask> wipeL1OnFailure,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await l2Op(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
        {
            _OpenDistributedCacheCircuit(exception, circuitKey);
            _logger.LogFailedToWriteToL2Cache(exception, circuitKey);
            await wipeL1OnFailure(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public async ValueTask<long> SetAddAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(value);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var items = value.AsArray();
        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        // CAS / non-replay-safe set mutation: never queue recovery — the set delta can't be safely replayed later.
        var addedCount = await _RunL2WriteWithBreakerGuardAsync(
                key,
                ct => l2Cache.SetAddAsync(key, items, expiration, ct),
                async ct => await _L1For(key).RemoveAsync(key, ct).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        // Null members and a zero expiration store nothing.
        var stored = expiration is not { Ticks: <= 0 } && Array.Exists(items, static item => item is not null);

        if (stored)
        {
            // A removal of this key that still waits for replay is older than these members and would delete them.
            RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);
        }

        // Sets live only in L2 (see _GetSetMembersAsync), but L1 can still hold a plain value stored under this key
        // before it became a set. L2 has already changed, so a caller that cancels now must not keep that value here.
        await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);

        await _PublishInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                // The add may have dropped a message that waited for replay. A caller that cancels now must not stop the
                // one that takes its place, and a failed one has to wait in turn. An add that stored nothing dropped
                // none, and queueing its message could replace a removal that is being replayed at this moment.
                CancellationToken.None,
                queueOnFailure: stored,
                writeGeneration: writeGeneration
            )
            .ConfigureAwait(false);

        return addedCount;
    }

    #endregion

    #region ICache - Remove Operations

    /// <inheritdoc />
    public async ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        bool removed;
        var queueRemoveRecovery = false;
        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        if (RecoveryQueue is not null && !_IsDistributedCacheCircuitClosed())
        {
            queueRemoveRecovery = true;
            removed = true;
        }
        else
        {
            try
            {
                removed = await l2Cache.RemoveAsync(key, cancellationToken).ConfigureAwait(false);
                RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);
            }
            catch (Exception exception)
                when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                // Trip the breaker on an L2 failure (no-op when the breaker duration is zero).
                _OpenDistributedCacheCircuit(exception, key);
                _logger.LogFailedToWriteToL2Cache(exception, key);

                if (RecoveryQueue is null)
                {
                    // Wipe L1 before surfacing the L2 failure so this node never keeps serving the value the caller
                    // asked to remove (mirrors RemoveAllAsync/TryReplaceAsync, which clear L1 first then rethrow).
                    await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                // Degraded mode: L1 is removed below BEFORE queueing replay so a concurrent recovery tick cannot
                // observe the pre-removal L1 entry and drop the remove as obsolete.
                queueRemoveRecovery = true;
                removed = true;
            }
        }

        var removeTimestamp = queueRemoveRecovery ? _timeProvider.GetUtcNow() : (DateTimeOffset?)null;
        await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);

        if (queueRemoveRecovery)
        {
            _QueueRemoveRecovery(key, writeGeneration, removeTimestamp);
        }

        // Only notify other nodes if the key actually existed and was removed
        if (removed)
        {
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                    CancellationToken.None,
                    queueOnFailure: true,
                    writeGeneration: writeGeneration
                )
                .ConfigureAwait(false);

            _coordinator.EventsHub.OnRemove(key);
        }

        return removed;
    }

    /// <inheritdoc />
    public async ValueTask<bool> ExpireAsync(string key, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        bool expired;
        var queueExpireRecovery = false;
        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        if (RecoveryQueue is not null && !_IsDistributedCacheCircuitClosed())
        {
            queueExpireRecovery = true;
            expired = true;
        }
        else
        {
            try
            {
                expired = await l2Cache.ExpireAsync(key, cancellationToken).ConfigureAwait(false);
                RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);
            }
            catch (Exception exception)
                when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                // Trip the breaker on an L2 failure (no-op when the breaker duration is zero).
                _OpenDistributedCacheCircuit(exception, key);
                _logger.LogFailedToWriteToL2Cache(exception, key);

                if (RecoveryQueue is null)
                {
                    // Logically expire L1 before surfacing the L2 failure so this node does not keep serving an entry
                    // the caller asked to expire (its fail-safe reserve is preserved, mirroring the success path).
                    await _L1For(key).ExpireAsync(key, CancellationToken.None).ConfigureAwait(false);
                    throw;
                }

                // Degraded mode: L1 is expired below BEFORE queueing replay so a concurrent recovery tick cannot
                // observe the pre-expiry fresh L1 entry and drop the expire as obsolete.
                queueExpireRecovery = true;
                expired = true;
            }
        }

        var expireTimestamp = queueExpireRecovery ? _timeProvider.GetUtcNow() : (DateTimeOffset?)null;
        // Logically expire the local copy too: a peer's reserve is preserved, and so is ours.
        await _L1For(key).ExpireAsync(key, CancellationToken.None).ConfigureAwait(false);

        if (queueExpireRecovery)
        {
            _QueueExpireRecovery(key, writeGeneration, expireTimestamp);
        }

        // Only notify other nodes if the key actually existed; the Expire flag tells receivers to logically
        // expire their L1 copy (preserving its fail-safe reserve) rather than remove it.
        if (expired)
        {
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage
                    {
                        InstanceId = _instanceId,
                        Key = key,
                        Expire = true,
                    },
                    CancellationToken.None,
                    queueOnFailure: true,
                    writeGeneration: writeGeneration
                )
                .ConfigureAwait(false);
        }

        return expired;
    }

    /// <inheritdoc />
    public async ValueTask<bool> RemoveIfEqualAsync<T>(
        string key,
        T? expected,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        // CAS / non-replay-safe delete: never queue recovery — the compare-and-delete outcome can't be safely
        // replayed. Wipe L1 so a possibly-stale local value is not served after the failure (mirrors
        // TryReplaceIfEqualAsync).
        var removed = await _RunL2WriteWithBreakerGuardAsync(
                key,
                ct => l2Cache.RemoveIfEqualAsync(key, expected, ct),
                async ct => await _L1For(key).RemoveAsync(key, ct).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (removed)
        {
            RecoveryQueue?.OnSuccessfulL2Operation(key, writeGeneration);
        }

        // Always remove from local cache unconditionally (local cache might have stale value)
        await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);

        // Only notify other nodes if the key was actually removed from distributed cache
        if (removed)
        {
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                    CancellationToken.None,
                    queueOnFailure: true,
                    writeGeneration: writeGeneration
                )
                .ConfigureAwait(false);

            _coordinator.EventsHub.OnRemove(key);
        }

        return removed;
    }

    /// <inheritdoc />
    public async ValueTask<int> RemoveAllAsync(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNull(cacheKeys);
        cancellationToken.ThrowIfCancellationRequested();

        var items = cacheKeys.ToArray();
        var writeGeneration = RecoveryQueue?.NextWriteGeneration();

        int removed;

        try
        {
            removed = await l2Cache.RemoveAllAsync(items, cancellationToken).ConfigureAwait(false);

            if (RecoveryQueue is not null)
            {
                foreach (var item in items)
                {
                    RecoveryQueue.OnSuccessfulL2Operation(item, writeGeneration);
                }
            }
        }
        catch (Exception exception)
        {
            // A caller that cancels says nothing about the health of L2.
            if (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                if (items.Length > 0)
                {
                    _OpenDistributedCacheCircuit(exception, items[0]);
                }

                _logger.LogFailedBulkL2CacheOperation(exception, items.Length);
            }

            // Bulk ops are not captured by auto-recovery in v1 (issue #440), and L2 may have removed some of the keys
            // before it stopped. Drop them all here and on the peers, then rethrow so the caller is not told the bulk
            // remove succeeded.
            await _L1ForAll().RemoveAllAsync(items, CancellationToken.None).ConfigureAwait(false);

            if (items.Length > 0)
            {
                await _PublishUnfinishedBulkAsync(
                        new CacheInvalidationMessage { InstanceId = _instanceId, Keys = items }
                    )
                    .ConfigureAwait(false);
            }

            throw;
        }

        await _L1ForAll().RemoveAllAsync(items, CancellationToken.None).ConfigureAwait(false);

        // Only notify other nodes if keys were actually removed
        if (removed > 0)
        {
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Keys = items },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        _coordinator.EventsHub.OnRemoveAll(removed);

        return removed;
    }

    /// <summary>
    /// Tells the peers to drop what a bulk operation covered that L2 did not finish, because it failed or because its
    /// caller cancelled: L2 may have changed some of it first, and the peers still hold those entries in L1. Never
    /// throws, so the caller rethrows what stopped L2.
    /// </summary>
    private async ValueTask _PublishUnfinishedBulkAsync(CacheInvalidationMessage message)
    {
        try
        {
            await _PublishInvalidationAsync(message, CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031, ERP022 // The publish logs its own failure, and what stopped L2 is what the caller must see.
        catch (Exception)
        {
            // The caller rethrows what stopped L2.
        }
#pragma warning restore CA1031, ERP022
    }

    /// <inheritdoc />
    public async ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(prefix);
        cancellationToken.ThrowIfCancellationRequested();

        var writeGeneration = RecoveryQueue?.NextWriteGeneration();
        int removed;

        try
        {
            removed = await l2Cache.RemoveByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
            RecoveryQueue?.OnSuccessfulL2PrefixOperation(prefix, writeGeneration);
        }
        catch (Exception exception)
        {
            if (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
            {
                _OpenDistributedCacheCircuit(exception, prefix);
                _logger.LogFailedToWriteToL2Cache(exception, prefix);
            }

            // Handled as in RemoveAllAsync: the sweep is never queued for recovery, and L2 removes the keys in batches,
            // so this node and the peers drop every matching entry before the caller sees what stopped it.
            await _L1ForAll().RemoveByPrefixAsync(prefix, CancellationToken.None).ConfigureAwait(false);
            await _PublishUnfinishedBulkAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Prefix = prefix }
                )
                .ConfigureAwait(false);

            throw;
        }

        await _L1ForAll().RemoveByPrefixAsync(prefix, CancellationToken.None).ConfigureAwait(false);

        // Only notify other nodes if keys were actually removed
        if (removed > 0)
        {
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Prefix = prefix },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        _coordinator.EventsHub.OnRemoveByPrefix(prefix, removed);

        return removed;
    }

    /// <inheritdoc />
    public async ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(tag);
        cancellationToken.ThrowIfCancellationRequested();

        // One timestamp generated here flows through L1, the broadcast, and L2 (FusionCache's single-clock model),
        // so every node — origin and peers — version-pins this invalidation against the same instant.
        var invalidatedAt = _timeProvider.GetUtcNow();

        // This node FIRST and unconditional: the local marker bumps are in-process and infallible, so this node's own
        // invalidation always takes effect even when L2 is unreachable.
        await _ApplyTagInvalidationAsync(tag, invalidatedAt).ConfigureAwait(false);

        // Broadcast carrying the timestamp so peers seed their L1/L2 from the origin clock; publish before the L2
        // bump to minimize the window in which a peer re-populates its L1 from a not-yet-invalidated L2. The same
        // message is reused as the auto-recovery replay payload (re-broadcast at its original timestamp).
        var message = new CacheInvalidationMessage
        {
            InstanceId = _instanceId,
            Tag = tag,
            Timestamp = invalidatedAt,
        };
        await _PublishInvalidationAsync(message, cancellationToken).ConfigureAwait(false);
        CachingMetrics.RecordInvalidation(
            _metricCacheName,
            CachingMetrics.InvalidationTag,
            CachingMetrics.DirectionPublish
        );
        _coordinator.EventsHub.OnInvalidation(CacheInvalidationKind.Tag, CacheInvalidationDirection.Publish, tag);

        // L2 marker bump is best-effort under the circuit breaker. When the L2 supports timestamped marker writes
        // (ISeedableTagMarkerCache) and auto-recovery is enabled, a skipped/failed bump is queued and replayed at
        // its original timestamp on recovery; otherwise it is bounded by each entry's physical TTL.
        await _BumpL2MarkerBestEffortAsync(
                (writer, ct) => writer.WriteTagMarkerAsync(tag, invalidatedAt, ct),
                ct => l2Cache.RemoveByTagAsync(tag, ct),
                _TagMarkerRecoveryKey(tag),
                message,
                tag,
                cancellationToken
            )
            .ConfigureAwait(false);

        _coordinator.EventsHub.OnRemoveByTag(tag);
    }

    /// <inheritdoc />
    public async ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        // Single-clock model (see RemoveByTagAsync): this node first and unconditional, then broadcast, then
        // best-effort L2 under the circuit breaker. Reserves are preserved on all tiers (logical clear, not a
        // physical wipe).
        var invalidatedAt = _timeProvider.GetUtcNow();
        await _ApplyClearAsync(invalidatedAt).ConfigureAwait(false);

        var message = new CacheInvalidationMessage
        {
            InstanceId = _instanceId,
            Clear = true,
            Timestamp = invalidatedAt,
        };
        await _PublishInvalidationAsync(message, cancellationToken).ConfigureAwait(false);
        CachingMetrics.RecordInvalidation(
            _metricCacheName,
            CachingMetrics.InvalidationClear,
            CachingMetrics.DirectionPublish
        );
        _coordinator.EventsHub.OnInvalidation(CacheInvalidationKind.Clear, CacheInvalidationDirection.Publish);

        await _BumpL2MarkerBestEffortAsync(
                (writer, ct) => writer.WriteClearMarkerAsync(invalidatedAt, ct),
                ct => l2Cache.ClearAsync(ct),
                _ClearMarkerRecoveryKey,
                message,
                "*",
                cancellationToken
            )
            .ConfigureAwait(false);

        _coordinator.EventsHub.OnClear();
    }

    // Synthetic recovery-queue keys for marker bumps. The NUL prefix keeps them in their own namespace within the
    // queue's key-keyed dictionary so they never collide with real cache keys (and per-tag keys coalesce naturally).
    private const string _ClearMarkerRecoveryKey = "\0hybrid-marker:clear";
    private const string _RemoveMarkerRecoveryKey = "\0hybrid-marker:remove";

    // A new cache instance can reuse its configured backplane ID, so Redis needs a separate flush origin.
    private readonly string _flushOrigin = Guid.NewGuid().ToString("N");
    private long _flushSequence;

    private static string _TagMarkerRecoveryKey(string tag)
    {
        return $"\0hybrid-marker:tag:{tag}";
    }

    /// <summary>
    /// Applies a Family-2 marker bump (tag/clear/remove) to L2 as a best-effort operation: skipped when the
    /// distributed-cache circuit is open, and on failure it trips the circuit and logs rather than propagating —
    /// the caller has already applied the invalidation to this node and broadcast it. When the L2 supports
    /// timestamped marker writes (<see cref="ISeedableTagMarkerCache"/>) and auto-recovery is enabled, a
    /// skipped/failed bump is queued and replayed at its <em>original</em> timestamp (raise-only durable write) on
    /// recovery; otherwise the shared-store marker is bounded by each entry's physical TTL. A successful bump
    /// supersedes any queued recovery for the same marker. Honours
    /// <see cref="HybridCacheOptions.ReThrowDistributedCacheExceptions"/>.
    /// </summary>
    private async ValueTask _BumpL2MarkerBestEffortAsync(
        Func<ISeedableTagMarkerCache, CancellationToken, ValueTask> writeMarker,
        Func<CancellationToken, ValueTask> fallbackBump,
        string recoveryKey,
        CacheInvalidationMessage message,
        string circuitKey,
        CancellationToken cancellationToken
    )
    {
        var writer = l2Cache as ISeedableTagMarkerCache;

        if (!_IsDistributedCacheCircuitClosed())
        {
            // Circuit open: skip the live write. Queue for replay only when the L2 can re-assert the original
            // timestamp (raise-only timestamped write) and auto-recovery is on.
            if (writer is not null && RecoveryQueue is not null)
            {
                _QueueMarkerRecovery(writer, writeMarker, recoveryKey, message);
            }

            return;
        }

        try
        {
            if (writer is not null)
            {
                await writeMarker(writer, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await fallbackBump(cancellationToken).ConfigureAwait(false);
            }

            // A successful live bump supersedes a queued bump for the SAME marker only when this write's generation
            // is at least as new — an older live write (raise-only, so it left a newer marker intact) must not drop
            // a queued newer-generation bump, or that newer invalidation would be lost on the shared store.
            RecoveryQueue?.OnSuccessfulMarkerBump(recoveryKey, message.Timestamp ?? _timeProvider.GetUtcNow());
        }
        catch (Exception exception) when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
        {
            _OpenDistributedCacheCircuit(exception, circuitKey);
            _logger.LogFailedToWriteToL2Cache(exception, circuitKey);

            if (writer is not null && RecoveryQueue is not null)
            {
                _QueueMarkerRecovery(writer, writeMarker, recoveryKey, message);
            }

            if (cacheOptions.ReThrowDistributedCacheExceptions)
            {
                throw;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask<long> SetRemoveAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        _ThrowIfDisposed();
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(value);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var items = value.AsArray();

        // CAS / non-replay-safe set mutation: never queue recovery — the set delta can't be safely replayed later.
        var removedCount = await _RunL2WriteWithBreakerGuardAsync(
                key,
                ct => l2Cache.SetRemoveAsync(key, items, expiration, ct),
                async ct => await _L1For(key).RemoveAsync(key, ct).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);

        // Sets live only in L2 (see _GetSetMembersAsync), but L1 can still hold a plain value stored under this key
        // before it became a set. L2 has already changed, so a caller that cancels now must not keep that value here.
        await _L1For(key).RemoveAsync(key, CancellationToken.None).ConfigureAwait(false);

        // Only notify other nodes if items were actually removed
        if (removedCount > 0)
        {
            await _PublishInvalidationAsync(
                    new CacheInvalidationMessage { InstanceId = _instanceId, Key = key },
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }

        return removedCount;
    }

    /// <inheritdoc />
    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        _ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        // Single-clock model (see RemoveByTagAsync): this node first and unconditional (the physical L1 wipe drops
        // the local fail-safe reserves), then broadcast FlushAll carrying the timestamp, then bump the L2
        // remove-generation marker best-effort under the circuit breaker. On a distributed tier FlushAsync is a
        // logical remove marker (cluster-safe, no physical wipe).
        var invalidatedAt = _timeProvider.GetUtcNow();
        var sequencedFlush = l2Cache as ISequencedCacheFlush;
        var sequence = sequencedFlush is null ? 0 : Interlocked.Increment(ref _flushSequence);

        await _ApplyFlushAsync(invalidatedAt).ConfigureAwait(false);

        var message = new CacheInvalidationMessage
        {
            InstanceId = _instanceId,
            FlushAll = true,
            Timestamp = invalidatedAt,
        };
        await _PublishInvalidationAsync(message, cancellationToken).ConfigureAwait(false);
        CachingMetrics.RecordInvalidation(
            _metricCacheName,
            CachingMetrics.InvalidationFlush,
            CachingMetrics.DirectionPublish
        );
        _coordinator.EventsHub.OnInvalidation(CacheInvalidationKind.Flush, CacheInvalidationDirection.Publish);

        // Timestamp-only recovery coalesces writes to the same marker. A sequenced flush keeps its own queue
        // slot so an older live flush at that same timestamp cannot drop it before it reaches the remote tier.
        var recoveryKey = sequencedFlush is null
            ? _RemoveMarkerRecoveryKey
            : string.Create(CultureInfo.InvariantCulture, $"{_RemoveMarkerRecoveryKey}:{sequence}");
        await _BumpL2MarkerBestEffortAsync(
                (writer, ct) =>
                    sequencedFlush is null
                        ? writer.WriteRemoveMarkerAsync(invalidatedAt, ct)
                        : sequencedFlush.WriteSequencedRemoveMarkerAsync(invalidatedAt, _flushOrigin, sequence, ct),
                ct => l2Cache.FlushAsync(ct),
                recoveryKey,
                message,
                "__remove",
                cancellationToken
            )
            .ConfigureAwait(false);

        _coordinator.EventsHub.OnFlush();
    }

    #endregion
}
