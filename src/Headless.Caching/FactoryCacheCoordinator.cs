// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Headless.Checks;
using Headless.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Headless.Caching;

/// <summary>Coordinates factory-backed cache operations across cache providers.</summary>
[PublicAPI]
public sealed partial class FactoryCacheCoordinator(
    TimeProvider timeProvider,
    ILogger? logger = null,
    ICacheFactoryLockProvider? factoryLockProvider = null,
    string? cacheName = null,
    string? cacheTier = null,
    bool includeKeyInTraces = false,
    CacheEventsConfig? eventsConfig = null
) : IDisposable
{
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly KeyedAsyncLock _keyedLock = new();

    // One signal per key while a holder of the per-key lock runs the factory. Callers that miss during the run wait
    // on it instead of queueing on the mutex, then read the store concurrently: without it they drain the mutex one
    // at a time, each paying a full store read under the lock after the value is already written. The signal
    // carries only "a value was written", never the value, so every caller still materializes its own copy.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _inFlightFactories = new(
        StringComparer.Ordinal
    );

    // Counts releases of the per-key lock, striped by key hash. A get-or-add snapshots its key's stripe before its
    // first store read; if the stripe is unchanged once it holds the lock, no in-process holder of that key released
    // in between, so no in-process factory wrote after that read and the under-lock re-read (a network round trip on
    // a remote or hybrid store) would only repeat it. A stripe shared by another key only costs an extra re-read.
    private const int _KeyLockReleaseStripeCount = 1024;
    private readonly long[] _keyLockReleases = new long[_KeyLockReleaseStripeCount];

    private readonly ILogger _logger = logger ?? NullLogger<FactoryCacheCoordinator>.Instance;

    // The owning cache's event hub. Constructed here (rather than by the provider) so a provider using a primary
    // constructor can share the single hub without a field-initializer cross-reference. Providers read it via
    // EventsHub to surface cache.Events and to fire their own direct-op events. When it has no subscribers the hot
    // path short-circuits (HasSubscribers). Coordinator-owned events (factory outcome, fail-safe, refresh,
    // factory-write set) always dispatch through the bounded background FIFO (see CacheEventsHub) because they can be
    // emitted while the per-key factory lock is held. Hybrid (tier == hybrid) also gets L1/L2 sub-hubs.
    /// <summary>The event hub owned by this coordinator and shared with the provider (its <c>cache.Events</c> and direct-op emissions).</summary>
    public CacheEventsHub EventsHub { get; } =
        new(
            string.IsNullOrEmpty(cacheName) ? CachingDiagnostics.DefaultCacheName : cacheName,
            _MapTierEnum(cacheTier),
            eventsConfig,
            logger,
            withTierSubHubs: string.Equals(
                cacheTier ?? CachingMetrics.TierHybrid,
                CachingMetrics.TierHybrid,
                StringComparison.Ordinal
            )
        );

    private static CacheTier _MapTierEnum(string? cacheTier) =>
        cacheTier switch
        {
            CachingMetrics.TierL1 => CacheTier.L1,
            CachingMetrics.TierL2 => CacheTier.L2,
            _ => CacheTier.Hybrid,
        };

    // Instrumentation identity (see CachingDiagnostics): the headless.cache.name / headless.cache.tier dimensions
    // and whether the raw key may appear on spans. Supplied by the constructing provider (in-memory=l1, redis=l2,
    // hybrid=hybrid); the key never appears on any metric and only on spans when includeKeyInTraces is set.
    private readonly string _cacheName = string.IsNullOrEmpty(cacheName)
        ? CachingDiagnostics.DefaultCacheName
        : cacheName;

    private readonly string _cacheTier = cacheTier ?? CachingMetrics.TierHybrid;
    private const int _MaxInertWarningKeys = 1024;

    // Re-emit the "cap reached" notice once every this many post-cap suppressed occurrences so the misconfiguration
    // stays observable on a long-lived coordinator instead of being logged exactly once and then going silent.
    private const int _InertCapReLogInterval = 1024;
    private readonly ConcurrentDictionary<string, byte> _softTimeoutInertWarnings = new(StringComparer.Ordinal);

    // Counts inert keys suppressed after the per-key warning set hit _MaxInertWarningKeys. Drives the periodic
    // cap-reached re-log (every _InertCapReLogInterval). Interlocked-incremented on the timeout-selection hot path.
    private long _softTimeoutInertCapSuppressed;

    /// <summary>Signals test code that a detached background completion has registered its ceiling timer.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    internal Action? BackgroundCompletionCeilingTimerRegistered { get; set; }

    /// <summary>Signals test code that a foreground factory timeout timer has been registered.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    internal Action? FactoryTimeoutTimerRegistered { get; set; }

    /// <summary>Signals test code that a detached background operation (soft-timeout completion or eager refresh) has finished or abandoned its factory.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    internal Action? BackgroundOperationFinished { get; set; }

    // The in-process store can discard idle tag history only while no coordinator lock owner can publish.
    internal Action<bool>? TrackFactoryPublication { get; init; }

    /// <summary>Gets or creates a cache value by using the provider store primitive.</summary>
    /// <remarks>
    /// This overload adapts the simple value factory onto the conditional-factory engine
    /// (<see cref="GetOrAddAsync{T}(IFactoryCacheStore, string, Func{CacheFactoryContext{T}, CancellationToken, ValueTask{CacheFactoryResult{T}}}, CacheEntryOptions, CancellationToken)"/>),
    /// so both overloads share one state machine with identical timeout, fail-safe, and refresh semantics.
    /// </remarks>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="store">The provider store.</param>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">The value factory.</param>
    /// <param name="options">The cache entry options.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        IFactoryCacheStore store,
        string key,
        Func<CancellationToken, ValueTask<T?>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(factory);

        // Wrap the simple factory in a struct adapter whose instance method becomes the delegate target. The
        // struct is boxed once when the delegate is formed, REPLACING the compiler-generated display class a
        // capturing lambda would allocate — the heap-object count is unchanged, but the shape is explicit and
        // carries no captured-variable lifetime hazards. (A truly zero-alloc fast path would require inlining
        // the L1-hit check here before forming any delegate; not done.)
        var adapter = new SimpleFactoryAdapter<T>(factory);
        return GetOrAddAsync<T>(store, key, adapter.InvokeAsync, options, cancellationToken);
    }

    /// <summary>
    /// Gets or refreshes a cache value using a conditional factory (the HTTP-304 pattern). The factory receives a
    /// <see cref="CacheFactoryContext{T}"/> carrying the last-known cached value and its validators and returns
    /// <see cref="CacheFactoryContext{T}.NotModified"/> to re-stamp the existing entry as fresh, or
    /// <see cref="CacheFactoryContext{T}.Modified(T, string?, DateTime?)"/> to replace it. The factory may also
    /// replace <see cref="CacheFactoryContext{T}.Options"/> before returning (adaptive caching); the replacement
    /// is re-validated before the write and an invalid mutation throws after the factory has run.
    /// </summary>
    /// <typeparam name="T">The cached value type.</typeparam>
    /// <param name="store">The provider store.</param>
    /// <param name="key">The cache key.</param>
    /// <param name="factory">The conditional value factory; receives the per-execution context and the cancellation token.</param>
    /// <param name="options">The cache entry options; the factory may replace them via the context.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        IFactoryCacheStore store,
        string key,
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(store);
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(factory);
        _ValidateOptions(options);

        if (options.UseDistributedFactoryLock && factoryLockProvider is null)
        {
            throw new InvalidOperationException(
                $"{nameof(CacheEntryOptions)}.{nameof(CacheEntryOptions.UseDistributedFactoryLock)} is enabled for "
                    + $"cache key '{key}' but no {nameof(ICacheFactoryLockProvider)} is registered. Reference the "
                    + "Headless.Caching.DistributedLocks adapter package and call "
                    + "setup.UseDistributedFactoryLock() inside AddHeadlessCaching, or disable the option."
            );
        }

        cancellationToken.ThrowIfCancellationRequested();

        var diagnosticsEnabled = CachingDiagnostics.IsEnabled;
        var eventsActive = EventsHub.HasSubscribers;

        // Zero-overhead when unobserved: no metric/span listener AND no event subscriber means no span, no outcome
        // resolution, and no event work.
        if (!diagnosticsEnabled && !eventsActive)
        {
            var (fastValue, _) = await _RunGetOrAddAsync(
                    store,
                    key,
                    factory,
                    options,
                    activity: null,
                    cancellationToken
                )
                .ConfigureAwait(false);

            return fastValue;
        }

        using var activity = diagnosticsEnabled ? _StartGetOrAddActivity(key) : null;

        try
        {
            var (value, reachedFactory) = await _RunGetOrAddAsync(
                    store,
                    key,
                    factory,
                    options,
                    activity,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var outcome = _ResolveGetOrAddOutcome(value, reachedFactory);

            if (diagnosticsEnabled)
            {
                CachingMetrics.RecordRequest(_cacheName, CachingMetrics.OperationGetOrAdd, outcome, _cacheTier);
                activity?.SetTag(CachingMetrics.TagOutcome, outcome);
            }

            // Aggregate get-or-add outcome event, emitted exactly once here (after _RunGetOrAddAsync has released the
            // per-key lock) so it is deadlock-safe and reflects the resolved outcome (never a premature miss).
            _EmitGetOrAddOutcome(key, outcome);

            return value;
        }
        catch (Exception exception) when (!_IsStoppedByCaller(exception, cancellationToken))
        {
            // A caller-visible failure (hard timeout with no fail-safe, propagated store/factory exception).
            // Fail-safe activation is NOT an error (recorded as a span event instead).
            activity?.SetStatus(ActivityStatusCode.Error, exception.Message);
            throw;
        }
    }

    // Core get-or-add engine. Returns the caller-facing value paired with ReachedFactory: true once the operation
    // commits to running the factory, so the wrapper can distinguish a fresh store hit (never ran the factory) from
    // a factory-computed miss. `activity` is the parent cache.get_or_add span, used to attach fail-safe span events.
    private async ValueTask<(CacheValue<T> Value, bool ReachedFactory)> _RunGetOrAddAsync<T>(
        IFactoryCacheStore store,
        string key,
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions options,
        Activity? activity,
        CancellationToken cancellationToken
    )
    {
        // Tracks whether this call commits to running the factory (surfaced as the ReachedFactory tuple field): a
        // fresh store hit stays false, a factory-computed miss becomes true. Read only on the wrapper's normal-return
        // path, so exception exits never observe it.
        var reachedFactory = false;

        // Per-tier read control: skip reading L1 and/or L2 on a multi-tier (hybrid) store. Setting both is a miss,
        // matching SkipCacheRead; single-tier providers ignore the flags. Derived once and threaded through every
        // store read of this operation (pre-lock, under-lock, post-distributed-lock, and eager-refresh double-check)
        // so all reads share one tier policy.
        var readOptions = FactoryCacheReadOptions.FromEntryOptions(options);

        // Every read after the first repeats it for the same logical operation, so a multi-tier store records no
        // per-tier hit or miss for it and its per-tier counters count one read per get-or-add.
        var recheckOptions = readOptions with { IsRecheck = true };
        var releasesBeforeRead = _ReadKeyLockReleases(key);

        // Force-refresh (SkipCacheRead): bypass every store read and go straight to the factory. NotFound makes
        // the freshness/stale checks below false, so the read short-circuits and the eager/sliding read-path
        // helpers never fire; the per-key lock and any distributed lease are still acquired/released normally,
        // and staleCandidate stays NotFound so fail-safe cannot serve a reserve (none was read).
        var entry = options.SkipCacheRead
            ? CacheStoreEntry<T>.NotFound
            : await _TryGetEntryAsync<T>(store, key, readOptions, cancellationToken).ConfigureAwait(false);
        var now = _GetUtcNow();

        if (_IsFreshForFactoryRead(options, entry, now))
        {
            await _TryRearmSlidingEntryAsync(store, key, entry, now).ConfigureAwait(false);
            _MaybeStartEagerRefresh(store, key, factory, options, entry, now);
            return (_ToCacheValue(entry, isStale: false), reachedFactory);
        }

        if (_ShouldServeStaleImmediately(options, entry, now))
        {
            return (_ToCacheValue(entry, isStale: true), reachedFactory);
        }

        var staleCandidate = _IsStaleCandidate(entry, now) ? entry : CacheStoreEntry<T>.NotFound;
        var lockTimeout = _SelectLockTimeout(options, staleCandidate, now);
        var remainingLockTimeout = lockTimeout;

        // A force-refresh caller must run its own factory, so it never joins another caller's run.
        if (!options.SkipCacheRead && _inFlightFactories.TryGetValue(key, out var inFlight))
        {
            var waitStart = _timeProvider.GetTimestamp();
            bool? wroteValue;

            try
            {
                wroteValue =
                    lockTimeout == Timeout.InfiniteTimeSpan
                        ? await inFlight.Task.WaitAsync(cancellationToken).ConfigureAwait(false)
                        : await inFlight
                            .Task.WaitAsync(lockTimeout, _timeProvider, cancellationToken)
                            .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The wait shares the lock budget, so running out of it here is the lock-timeout outcome below.
                wroteValue = null;
            }

            if (wroteValue == true)
            {
                // Same double-check the caller would run under the lock, minus the lock: a fresh entry is served
                // as a hit; anything else (removed or overwritten since the write) falls through to the lock path.
                releasesBeforeRead = _ReadKeyLockReleases(key);
                entry = await _TryGetEntryAsync<T>(store, key, recheckOptions, cancellationToken).ConfigureAwait(false);
                now = _GetUtcNow();

                if (_IsFreshForFactoryRead(options, entry, now))
                {
                    await _TryRearmSlidingEntryAsync(store, key, entry, now).ConfigureAwait(false);
                    return (_ToCacheValue(entry, isStale: false), reachedFactory);
                }

                if (_ShouldServeStaleImmediately(options, entry, now))
                {
                    return (_ToCacheValue(entry, isStale: true), reachedFactory);
                }

                if (_IsStaleCandidate(entry, now))
                {
                    staleCandidate = entry;
                }
            }

            if (wroteValue is null)
            {
                remainingLockTimeout = TimeSpan.Zero;
            }
            else if (lockTimeout != Timeout.InfiniteTimeSpan)
            {
                remainingLockTimeout = lockTimeout - _timeProvider.GetElapsedTime(waitStart);
            }
        }

        var acquired =
            remainingLockTimeout == Timeout.InfiniteTimeSpan || remainingLockTimeout > TimeSpan.Zero
                ? await _keyedLock
                    .LockAsync(key, remainingLockTimeout, _timeProvider, cancellationToken)
                    .ConfigureAwait(false)
                : null;

        if (acquired is not { } releaser)
        {
            // With a stale reserve the wait is the soft timeout and we serve stale; without one it is LockTimeout
            // and _ToCacheValue(NotFound) degrades to a miss (NoValue).
            _logger.LogCacheFactoryTimedOut(key, staleCandidate.Found ? "lock-soft" : "lock-timeout", lockTimeout);
            return (_ToCacheValue(staleCandidate, isStale: true), reachedFactory);
        }

        TrackFactoryPublication?.Invoke(true);
        var ownsReleaser = true;
        IAsyncDisposable? distributedLease = null;

        // The per-key lock is exclusive and every holder removes its own signal before releasing it, so no other
        // signal can be registered for this key here.
        var inFlightSignal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _inFlightFactories[key] = inFlightSignal;

        try
        {
            // Force-refresh skips the under-lock re-check too: there is no cached value to honor, so go straight
            // to the factory while still holding the per-key lock for single-flight. The re-check also runs only
            // when another in-process holder of this key released the lock since the last read; otherwise nothing
            // in this process can have written in between. A write from another node in that window was never
            // excluded without the distributed factory lock, whose own re-read below covers it.
            if (!options.SkipCacheRead && _ReadKeyLockReleases(key) != releasesBeforeRead)
            {
                entry = await _TryGetEntryAsync<T>(store, key, recheckOptions, cancellationToken).ConfigureAwait(false);
                now = _GetUtcNow();

                if (_IsFreshForFactoryRead(options, entry, now))
                {
                    await _TryRearmSlidingEntryAsync(store, key, entry, now).ConfigureAwait(false);
                    inFlightSignal.TrySetResult(true);
                    return (_ToCacheValue(entry, isStale: false), reachedFactory);
                }

                if (_ShouldServeStaleImmediately(options, entry, now))
                {
                    return (_ToCacheValue(entry, isStale: true), reachedFactory);
                }

                if (_IsStaleCandidate(entry, now))
                {
                    staleCandidate = entry;
                }
            }

            if (options.UseDistributedFactoryLock)
            {
                // Cross-node single-flight: acquire the distributed lock with the same wait budget the local lock
                // used (soft timeout when a fail-safe stale reserve can absorb the elapse, LockTimeout otherwise),
                // so the degradation semantics on elapse mirror the local lock-timeout path exactly.
                var distributedLockTimeout = _SelectLockTimeout(options, staleCandidate, now);
                var lockActivity = CachingDiagnostics.Start("cache.factory_lock");

                try
                {
                    distributedLease = await factoryLockProvider!
                        .TryAcquireAsync(_cacheName, key, distributedLockTimeout, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (!_IsStoppedByCaller(exception, cancellationToken))
                {
                    // A throwing acquire means the lock backend is down (vs null = held elsewhere). Stale beats
                    // failure: with fail-safe and a usable stale reserve, serve it without running the factory and
                    // restamp the throttle so per-call retries stop hammering the down backend. With no usable
                    // reserve the provider's failure propagates, mirroring the factory-throw fail-safe path.
                    now = _GetUtcNow();
                    lockActivity?.SetStatus(ActivityStatusCode.Error, exception.Message);
                    lockActivity?.Dispose();

                    if (!options.IsFailSafeEnabled || !_IsStaleCandidate(staleCandidate, now))
                    {
                        throw;
                    }

                    await _TryRestampStaleAsync(store, key, staleCandidate, options, now, CancellationToken.None)
                        .ConfigureAwait(false);

                    _logger.LogCacheFactoryLockAcquireFailed(exception, key, exception.GetType().Name);
                    _RecordFailSafe(activity, key, CachingMetrics.TriggerLockAcquireFailed);
                    return (_ToCacheValue(staleCandidate, isStale: true), reachedFactory);
                }
                catch
                {
                    // Caller cancellation bypasses the filtered catch above (it must propagate untouched);
                    // still dispose the span so it is exported and Activity.Current is restored for the caller.
                    lockActivity?.Dispose();
                    throw;
                }

                lockActivity?.Dispose();

                if (distributedLease is null)
                {
                    _logger.LogCacheFactoryTimedOut(
                        key,
                        staleCandidate.Found ? "distributed-lock-soft" : "distributed-lock-timeout",
                        distributedLockTimeout
                    );

                    return (_ToCacheValue(staleCandidate, isStale: true), reachedFactory);
                }

                // The previous lock owner on another node may have just written a fresh value to the shared store;
                // re-check before running the factory so the loser of the cross-node race serves the winner's value.
                // Force-refresh skips this re-check as well: the caller asked to bypass the cached read on both
                // tiers unconditionally, so a peer's fresh write must not short-circuit the forced factory run.
                if (!options.SkipCacheRead)
                {
                    entry = await _TryGetEntryAsync<T>(store, key, recheckOptions, cancellationToken)
                        .ConfigureAwait(false);
                    now = _GetUtcNow();

                    if (_IsFreshForFactoryRead(options, entry, now))
                    {
                        await _TryRearmSlidingEntryAsync(store, key, entry, now).ConfigureAwait(false);
                        inFlightSignal.TrySetResult(true);
                        return (_ToCacheValue(entry, isStale: false), reachedFactory);
                    }

                    if (_ShouldServeStaleImmediately(options, entry, now))
                    {
                        return (_ToCacheValue(entry, isStale: true), reachedFactory);
                    }

                    if (_IsStaleCandidate(entry, now))
                    {
                        staleCandidate = entry;
                    }
                }
            }

            // Committed to running the factory: this call is a miss (unless fail-safe serves a stale reserve),
            // never a fresh hit — flag it so the wrapper reports the get-or-add outcome correctly.
            reachedFactory = true;

            // One context per factory execution, built from the current physically-present entry so the factory
            // can see the last-known-good value and its validators (conditional refresh) and mutate the options
            // and tags it will be written with (adaptive caching).
            var context = _CreateFactoryContext(key, entry, options, now);

            var timeoutSelection = _SelectFactoryTimeout(options, staleCandidate, now, key);
            FactoryRunResult<CacheFactoryResult<T>> factoryResult;

            var factoryActivity = CachingDiagnostics.Start("cache.factory");
            var factoryStart = _timeProvider.GetTimestamp();
            var factoryStartedAt = _GetUtcNow();

            try
            {
                // Pass context and factory as separate parameters so _RunFactoryWithTimeoutAsync can invoke
                // factory(context, token) directly — no per-call closure allocation for the bound delegate.
                factoryResult = await _RunFactoryWithTimeoutAsync(
                        factory,
                        context,
                        key,
                        timeoutSelection.Timeout,
                        cancelOnTimeout: timeoutSelection.Kind == FactoryTimeoutKind.Hard,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (!_IsStoppedByCaller(exception, cancellationToken))
            {
                _RecordFactoryOutcome(factoryActivity, factoryStart, key, CachingMetrics.OutcomeError);
                factoryActivity?.Dispose();
                now = _GetUtcNow();

                if (!options.IsFailSafeEnabled || !_IsStaleCandidate(staleCandidate, now))
                {
                    throw;
                }

                await _TryRestampStaleAsync(store, key, staleCandidate, options, now, CancellationToken.None)
                    .ConfigureAwait(false);

                _logger.LogFailSafeActivated(key, exception.GetType().Name);
                _RecordFailSafe(activity, key, CachingMetrics.TriggerFactoryError);
                return (_ToCacheValue(staleCandidate, isStale: true), reachedFactory);
            }
            catch
            {
                // Caller cancellation bypasses the filtered catch above (it must propagate untouched);
                // still dispose the span so it is exported and Activity.Current is restored for the caller.
                factoryActivity?.Dispose();
                throw;
            }

            if (factoryResult.IsTimedOut)
            {
                _RecordFactoryOutcome(factoryActivity, factoryStart, key, CachingMetrics.OutcomeTimeout);
                factoryActivity?.Dispose();

                _logger.LogCacheFactoryTimedOut(
                    key,
                    _TimeoutKindLabel(timeoutSelection.Kind),
                    timeoutSelection.Timeout
                );

                if (factoryResult.IsSoftTimeout)
                {
                    // The distributed lease (when present) transfers into the background completion together with
                    // the local lock releaser, so the cross-node guard stays held until the detached factory lands.
                    _StartBackgroundCompletion(
                        store,
                        key,
                        context,
                        factoryResult.RunningTask,
                        factoryResult.InternalCancellationTokenSource,
                        staleCandidate,
                        options,
                        factoryStartedAt,
                        releaser,
                        distributedLease
                    );

                    ownsReleaser = false;
                    _RecordFailSafe(activity, key, CachingMetrics.TriggerFactoryTimeout);
                    return (_ToCacheValue(staleCandidate, isStale: true), reachedFactory);
                }

                _ObserveFaultedTask(factoryResult.RunningTask, key);
                // A non-cooperative factory may ignore the hard-timeout cancellation and later complete
                // successfully; its result is discarded (the caller already moved on). Log that at Debug so the
                // wasted work is visible. Disjoint with the fault observer (different continuation predicates).
                _ObserveDiscardedSuccess(factoryResult.RunningTask, key);

                now = _GetUtcNow();

                if (_IsStaleCandidate(staleCandidate, now))
                {
                    await _TryRestampStaleAsync(store, key, staleCandidate, options, now, CancellationToken.None)
                        .ConfigureAwait(false);

                    _logger.LogFailSafeActivated(key, nameof(CacheFactoryTimeoutException));
                    _RecordFailSafe(activity, key, CachingMetrics.TriggerFactoryTimeout);
                    return (_ToCacheValue(staleCandidate, isStale: true), reachedFactory);
                }

                throw new CacheFactoryTimeoutException(key, timeoutSelection.Timeout);
            }

            _RecordFactoryOutcome(factoryActivity, factoryStart, key, CachingMetrics.OutcomeSuccess);
            factoryActivity?.Dispose();

            var written = await _WriteFactoryResultAsync(
                    store,
                    key,
                    context,
                    factoryResult.Value,
                    sourceEntry: entry,
                    factoryStartedAt,
                    cancellationToken
                )
                .ConfigureAwait(false);

            inFlightSignal.TrySetResult(true);
            return (written, reachedFactory);
        }
        finally
        {
            // Every other exit (fail-safe, timeout, exception, soft-timeout hand-off) wrote no fresh value, so
            // joined callers fall back to the per-key lock exactly as if they had queued on it from the start.
            _inFlightFactories.TryRemove(new KeyValuePair<string, TaskCompletionSource<bool>>(key, inFlightSignal));
            inFlightSignal.TrySetResult(false);

            if (ownsReleaser)
            {
                // Release in reverse acquisition order: free the distributed lease (so other nodes can proceed)
                // before the local per-key lock. Covers every foreground completion path — fresh write, fail-safe
                // return, hard timeout, and exceptions; the soft-timeout path transfers ownership instead.
                if (distributedLease is not null)
                {
                    await _ReleaseFactoryLockAsync(distributedLease, key).ConfigureAwait(false);
                }

                _ReleaseKeyLock(key, releaser);
            }
        }
    }

    // Every release of the per-key lock goes through here so a waiting get-or-add sees that a holder may have
    // written since its last read. The count moves before the release so the next holder always observes it.
    private void _ReleaseKeyLock(string key, KeyedAsyncLock.Releaser releaser)
    {
        TrackFactoryPublication?.Invoke(false);
        Interlocked.Increment(ref _keyLockReleases[_KeyLockReleaseStripe(key)]);
        releaser.Dispose();
    }

    private long _ReadKeyLockReleases(string key) => Volatile.Read(ref _keyLockReleases[_KeyLockReleaseStripe(key)]);

    private static int _KeyLockReleaseStripe(string key) =>
        StringComparer.Ordinal.GetHashCode(key) & (_KeyLockReleaseStripeCount - 1);

    /// <inheritdoc />
    public void Dispose()
    {
        EventsHub.Dispose();
        _keyedLock.Dispose();
    }

    // Builds the per-execution factory context from the current physically-present entry: the last-known-good
    // value (including a cached null) plus its validators and tags. When no physical entry exists the context is
    // cold (HasStaleValue false, NoValue, null validators).
    private static CacheFactoryContext<T> _CreateFactoryContext<T>(
        string key,
        CacheStoreEntry<T> entry,
        CacheEntryOptions options,
        DateTime now
    )
    {
        if (!entry.IsPhysicallyPresent(now))
        {
            return new CacheFactoryContext<T>(CacheValue<T>.NoValue)
            {
                Key = key,
                Options = options,
                Tags = options.Tags,
            };
        }

        var staleValue = entry.IsNull
            ? new CacheValue<T>(default, hasValue: true)
            : new CacheValue<T>(entry.Value, hasValue: true);

        return new CacheFactoryContext<T>(staleValue)
        {
            Key = key,
            ETag = entry.ETag,
            LastModifiedAt = entry.LastModifiedAt,
            Options = options,
            // Call-provided tags win; otherwise carry the existing entry's tags forward.
            Tags = options.Tags ?? entry.Tags,
        };
    }

    // Persists a factory result as a fresh entry and returns the caller-facing value. Shared by the foreground
    // path, soft-timeout background completion, and eager refresh so conditional refresh (NotModified) and
    // adaptive options behave identically everywhere. A store-write failure on this path must propagate rather
    // than activate fail-safe (which would discard the fresh result). factoryStartedAt is the clock read taken just
    // before the factory began reading its source.
    private async ValueTask<CacheValue<T>> _WriteFactoryResultAsync<T>(
        IFactoryCacheStore store,
        string key,
        CacheFactoryContext<T> context,
        CacheFactoryResult<T> result,
        CacheStoreEntry<T> sourceEntry,
        DateTime factoryStartedAt,
        CancellationToken cancellationToken
    )
    {
        // Adaptive caching: the factory may have replaced the context's options. Re-validate before writing so an
        // invalid adaptive mutation throws (after the factory ran) instead of persisting a malformed entry.
        var options = context.Options;
        _ValidateOptions(options);
        // Factory-mutated context tags bypass options validation; hold them to the same envelope limits.
        CacheEntryStamps.ValidateTags(context.Tags, paramName: "context.Tags");

        T? value;
        string? eTag;
        DateTime? lastModifiedAt;

        if (result.IsNotModified)
        {
            if (!context.HasStaleValue)
            {
                // Unreachable through CacheFactoryContext<T>.NotModified() (which throws first); guards a
                // hand-constructed result so a cold miss can never silently cache a default value.
                throw new InvalidOperationException(
                    $"Cannot apply a NotModified result for cache key '{key}': no cached value exists to extend."
                );
            }

            // Conditional refresh: re-stamp the existing last-known-good value as fresh, preserving its
            // validators. A NotModified result's own validators are ignored.
            value = context.StaleValue.Value;
            eTag = context.ETag;
            lastModifiedAt = context.LastModifiedAt;
        }
        else
        {
            value = result.Value;
            eTag = result.ETag;
            lastModifiedAt = result.LastModifiedAt;
        }

        var now = _GetUtcNow();
        var stamps = CacheEntryStamps.Compute(options, now);

        // A NotModified extension re-stamps the existing value rather than producing a new one, so it must keep the
        // original birth time: carry the source entry's CreatedAt forward (falling back to the factory start only if
        // the source had none, e.g. a legacy/unframed reserve). A genuine new value is born when the factory started
        // reading its source, not when it returned: a tag removal or clear issued while the factory ran postdates
        // that instant, so it invalidates the value the factory read before it instead of being outlived by it.
        // The expiry stamps still count from the write.
        var createdAt = result.IsNotModified ? sourceEntry.CreatedAt ?? factoryStartedAt : factoryStartedAt;

        var entry = new CacheStoreEntryWrite<T>
        {
            Value = value,
            IsNull = value is null,
            LogicalExpiresAt = stamps.LogicalExpiresAt,
            PhysicalExpiresAt = stamps.PhysicalExpiresAt,
            SlidingExpiration = options.SlidingExpiration,
            EagerRefreshAt = stamps.EagerRefreshAt,
            ETag = eTag,
            LastModifiedAt = lastModifiedAt,
            CreatedAt = createdAt,
            TagTimestampResolutionTicks = result.IsNotModified ? sourceEntry.TagTimestampResolutionTicks : 0,
            Tags = context.Tags,
            ExpectedConcurrencyStamp = sourceEntry.ConcurrencyStamp,
            // A NotModified extension re-stamps the existing value: peers' cached bytes stay valid, so
            // multi-tier stores must not broadcast an invalidation for it.
            IsRestamp = result.IsNotModified,
            IsFactoryWrite = true,
            // Per-call tier-write control, taken from the (possibly adaptively-replaced) context options the same
            // way Tags are, so a conditional factory mutating its options also governs which tiers are written.
            SkipMemoryCacheWrite = options.SkipMemoryCacheWrite,
            SkipDistributedCacheWrite = options.SkipDistributedCacheWrite,
        };

        var persisted = await store.SetEntryAsync(key, in entry, cancellationToken).ConfigureAwait(false);

        if (persisted)
        {
            // A genuinely new signal (there is no `set` write metric on the factory path). Emitted on a background
            // FIFO because this write runs while the per-key factory lock is held.
            EventsHub.OnSet(key);
        }
        else
        {
            // CAS lost: a concurrent write changed the entry under the lock between our read and this set. Best-effort
            // by design — the freshly computed value still goes to the caller and the next read recomputes; we only
            // surface the loss for observability and never retry (a retry would re-run the factory under the lock).
            _logger.LogCacheFactoryWriteLostToConcurrentWrite(key);
        }

        return new CacheValue<T>(value, hasValue: true);
    }

    private async ValueTask<CacheStoreEntry<T>> _TryGetEntryAsync<T>(
        IFactoryCacheStore store,
        string key,
        FactoryCacheReadOptions readOptions,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await store.TryGetEntryAsync<T>(key, readOptions, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
        {
            _logger.LogCacheStoreReadFailed(exception, key);

            // A failed read counts as a miss, and a miss runs the factory: a caller that has cancelled wants neither.
            cancellationToken.ThrowIfCancellationRequested();

            return CacheStoreEntry<T>.NotFound;
        }
    }

    private static CacheValue<T> _ToCacheValue<T>(CacheStoreEntry<T> entry, bool isStale)
    {
        if (!entry.Found)
        {
            return CacheValue<T>.NoValue;
        }

        return entry.IsNull
            ? new CacheValue<T>(default, hasValue: true, isStale)
            : new CacheValue<T>(entry.Value, hasValue: true, isStale);
    }

    // A factory read serves an entry without running the factory when it is fresh, or when it is a fail-safe
    // reserve inside an open throttle window. The second case matters for a reserve a tag removal or clear
    // invalidated: the store reports it logically expired (its birth time predates the marker, and the throttle
    // restamp keeps that birth time so direct reads still miss it), so only ThrottledUntil tells this read that a
    // factory call already failed within the window. Gated on fail-safe so a caller that opted out never receives
    // a value the store reports as expired.
    private static bool _IsFreshForFactoryRead<T>(CacheEntryOptions options, CacheStoreEntry<T> entry, DateTime now)
    {
        return entry.IsFresh(now)
            || (options.IsFailSafeEnabled && entry.ThrottledUntil > now && _IsStaleCandidate(entry, now));
    }

    // A fail-safe stale candidate must carry a non-null physical expiration. A genuine fail-safe reserve
    // always has one (the coordinator writes it); requiring it here closes the throttle hole where a
    // null-physical entry would be served as stale without a throttle write, hammering the factory.
    private static bool _IsStaleCandidate<T>(CacheStoreEntry<T> entry, DateTime now)
    {
        return entry.IsPhysicallyPresent(now) && entry.PhysicalExpiresAt.HasValue;
    }

    // Serve-stale-immediately: with fail-safe enabled and a usable stale reserve, an entry flagged
    // ServeStaleImmediately is returned without contending for the factory lock. Deduped across the three
    // GetOrAddAsync re-check points (pre-lock, under-lock, after distributed-lock acquire).
    private static bool _ShouldServeStaleImmediately<T>(
        CacheEntryOptions options,
        CacheStoreEntry<T> entry,
        DateTime now
    )
    {
        return entry.ServeStaleImmediately && options.IsFailSafeEnabled && _IsStaleCandidate(entry, now);
    }

    // Soft timeout governs the waiter wait only when a stale reserve can be served on elapse; otherwise the
    // waiter is bounded by LockTimeout (default Timeout.InfiniteTimeSpan), and on elapse with no stale reserve
    // the waiter degrades to a miss. This mirrors FusionCache's GetAppropriateMemoryLockTimeout: a stale + fail-safe
    // + finite-soft caller waits FactorySoftTimeout, every other caller waits the base LockTimeout.
    private static TimeSpan _SelectLockTimeout<T>(
        CacheEntryOptions options,
        CacheStoreEntry<T> staleCandidate,
        DateTime now
    )
    {
        return
            options.IsFailSafeEnabled
            && _IsStaleCandidate(staleCandidate, now)
            && options.FactorySoftTimeout != Timeout.InfiniteTimeSpan
            ? options.FactorySoftTimeout
            : options.LockTimeout;
    }

    private FactoryTimeoutSelection _SelectFactoryTimeout<T>(
        CacheEntryOptions options,
        CacheStoreEntry<T> staleCandidate,
        DateTime now,
        string key
    )
    {
        if (options.FactorySoftTimeout != Timeout.InfiniteTimeSpan && !options.IsFailSafeEnabled)
        {
            // Cap the per-key dedup set so a high-cardinality key space under this misconfiguration cannot grow
            // memory without bound; the Count check before TryAdd may overshoot slightly under concurrency, which
            // is harmless for a warn-once notice.
            if (_softTimeoutInertWarnings.Count < _MaxInertWarningKeys && _softTimeoutInertWarnings.TryAdd(key, 0))
            {
                _logger.LogCacheSoftTimeoutInert(key, options.FactorySoftTimeout);
            }
            // Once the per-key warnings are capped, further inert keys are silently suppressed. Re-emit the cap
            // notice every _InertCapReLogInterval suppressed occurrences (not once-only) so the misconfiguration
            // stays observable over a long-lived service. Allocation-free: a single Interlocked.Increment with a
            // modulo check on the hot timeout-selection path.
            else if (_softTimeoutInertWarnings.Count >= _MaxInertWarningKeys)
            {
                var suppressed = Interlocked.Increment(ref _softTimeoutInertCapSuppressed);

                if (suppressed % _InertCapReLogInterval == 1)
                {
                    _logger.LogCacheSoftTimeoutInertCapReached(_MaxInertWarningKeys, suppressed);
                }
            }
        }

        var hasFallback = options.IsFailSafeEnabled && _IsStaleCandidate(staleCandidate, now);

        if (hasFallback && options.FactorySoftTimeout != Timeout.InfiniteTimeSpan)
        {
            return new FactoryTimeoutSelection(FactoryTimeoutKind.Soft, options.FactorySoftTimeout);
        }

        if (options.FactoryHardTimeout != Timeout.InfiniteTimeSpan)
        {
            return new FactoryTimeoutSelection(FactoryTimeoutKind.Hard, options.FactoryHardTimeout);
        }

        return new FactoryTimeoutSelection(FactoryTimeoutKind.None, Timeout.InfiniteTimeSpan);
    }

    // `factory` and `context` are passed as separate parameters (rather than a pre-bound closure) so the caller
    // does not allocate a display class on each cache miss — factory(context, token) is invoked inline here.
    private async ValueTask<FactoryRunResult<CacheFactoryResult<T>>> _RunFactoryWithTimeoutAsync<T>(
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheFactoryContext<T> context,
        string key,
        TimeSpan timeout,
        bool cancelOnTimeout,
        CancellationToken cancellationToken
    )
    {
        // No factory timeout configured: skip the delay timer/race machinery. A non-cancellable caller cannot
        // interrupt the factory, so await it directly (the common default-options hot path); allocate nothing.
        if (timeout == Timeout.InfiniteTimeSpan && !cancellationToken.CanBeCanceled)
        {
            var directValue = await factory(context, cancellationToken).ConfigureAwait(false);
            return FactoryRunResult<CacheFactoryResult<T>>.Completed(directValue);
        }

        CancellationTokenSource? internalCts = new();
        CancellationTokenRegistration cancellationRegistration = default;

        try
        {
            var factoryTask = factory(context, internalCts.Token).AsTask();
            Task? callerCancellationTask = null;

            if (cancellationToken.CanBeCanceled)
            {
                var cancellationTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                cancellationRegistration = cancellationToken.Register(
                    static state => ((TaskCompletionSource)state!).TrySetResult(),
                    cancellationTcs
                );
                callerCancellationTask = cancellationTcs.Task;
            }

            if (timeout == Timeout.InfiniteTimeSpan)
            {
                // Cancellable caller, no factory timeout: race the factory against caller cancellation only, with
                // no delay timer. Caller cancellation still wins, even against a non-cooperative factory.
                var untimedWinner = await Task.WhenAny(factoryTask, callerCancellationTask!).ConfigureAwait(false);

                if (untimedWinner == callerCancellationTask)
                {
                    await internalCts.CancelAsync().ConfigureAwait(false);
                    _ObserveFaultedTask(factoryTask, key);
                    // Defer disposal until the abandoned factory finishes so a non-cooperative factory never
                    // touches a disposed token source; null out so the finally does not dispose it under the factory.
                    CacheDetachedTask.DisposeAfter(internalCts, factoryTask);
                    internalCts = null;
                    throw new OperationCanceledException(cancellationToken);
                }

                return FactoryRunResult<CacheFactoryResult<T>>.Completed(await factoryTask.ConfigureAwait(false));
            }

            using var delayCts = new CancellationTokenSource();
            var delayTask = Task.Delay(timeout, _timeProvider, delayCts.Token);
            FactoryTimeoutTimerRegistered?.Invoke();

            var winner = callerCancellationTask is null
                ? await Task.WhenAny(factoryTask, delayTask).ConfigureAwait(false)
                : await Task.WhenAny(factoryTask, delayTask, callerCancellationTask).ConfigureAwait(false);

            if (winner == factoryTask)
            {
                await delayCts.CancelAsync().ConfigureAwait(false);
                var value = await factoryTask.ConfigureAwait(false);
                return FactoryRunResult<CacheFactoryResult<T>>.Completed(value);
            }

            if (winner == callerCancellationTask)
            {
                await internalCts.CancelAsync().ConfigureAwait(false);
                // The caller abandoned the wait but a non-cooperative factory may keep running and later fault.
                // Observe its task so the fault is logged rather than lost, mirroring the hard-timeout and
                // background-ceiling abandonment paths.
                _ObserveFaultedTask(factoryTask, key);
                // Defer disposal until the abandoned factory finishes so it never touches a disposed token source;
                // null out so the finally does not dispose it while the factory still holds the token.
                CacheDetachedTask.DisposeAfter(internalCts, factoryTask);
                internalCts = null;
                throw new OperationCanceledException(cancellationToken);
            }

            if (cancelOnTimeout)
            {
                await internalCts.CancelAsync().ConfigureAwait(false);
                // The factory is abandoned but may keep running; the caller observes its fault at the hard-timeout
                // branch. Defer CTS disposal until the factory finishes so it never touches a disposed token source.
                CacheDetachedTask.DisposeAfter(internalCts, factoryTask);
                internalCts = null;
                return FactoryRunResult<CacheFactoryResult<T>>.TimedOut(
                    factoryTask,
                    internalCancellationTokenSource: null
                );
            }

            await delayCts.CancelAsync().ConfigureAwait(false);
            var transferredCts = internalCts;
            internalCts = null;
            return FactoryRunResult<CacheFactoryResult<T>>.TimedOut(factoryTask, transferredCts);
        }
        finally
        {
            await cancellationRegistration.DisposeAsync().ConfigureAwait(false);
            internalCts?.Dispose();
        }
    }

    /// <summary>
    /// Returns whether <paramref name="exception"/> is the cancellation of the caller's own token, which a store must
    /// propagate instead of degrading. Everything else is a failure: an <see cref="OperationCanceledException"/> raised
    /// by an unrelated linked/internal token (for example a downstream timeout), and any other exception, even one that
    /// arrives after the caller cancelled, because a store can fail whether or not anyone still waits for it. Providers
    /// composing this engine (e.g. a hybrid store) should use this predicate for their best-effort catch filters so
    /// cancellation semantics stay consistent.
    /// </summary>
    /// <param name="exception">The exception thrown by the store operation.</param>
    /// <param name="cancellationToken">The caller's cancellation token.</param>
    [Pure]
    public static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken)
    {
        if (exception is not OperationCanceledException operationCanceled)
        {
            return false;
        }

        // Identity-match only when the caller supplied a cancellable token. CancellationToken.None compares equal
        // to a token-less OperationCanceledException's token (default == default), which would otherwise wrongly
        // suppress fail-safe for a downstream OCE when the caller passed no token (the default-token call shape).
        return cancellationToken.IsCancellationRequested
            || (cancellationToken.CanBeCanceled && operationCanceled.CancellationToken == cancellationToken);
    }

    // For the factory and the lock provider. They run code this cache does not own, where a cancelled command can
    // surface as the driver's own fault (SqlClient throws a SqlException), so whatever they throw after the caller
    // cancelled counts as its cancellation. Otherwise a caller that left would activate fail-safe and restamp the
    // throttle for everyone else.
    private static bool _IsStoppedByCaller(Exception exception, CancellationToken cancellationToken)
    {
        return cancellationToken.IsCancellationRequested || IsCallerCancellation(exception, cancellationToken);
    }

    private DateTime _GetUtcNow()
    {
        return _timeProvider.GetUtcNow().UtcDateTime;
    }

    private static DateTime _Min(DateTime left, DateTime right)
    {
        return left <= right ? left : right;
    }

    // Keep the structured TimeoutKind log value consistent (kebab/lower) with the other LogCacheFactoryTimedOut
    // call sites (lock-soft, lock-timeout, background-ceiling) so log-based monitoring can match on one shape.
    private static string _TimeoutKindLabel(FactoryTimeoutKind kind)
    {
        return kind switch
        {
            FactoryTimeoutKind.Soft => "soft",
            FactoryTimeoutKind.Hard => "hard",
            _ => "none",
        };
    }

    // Attach a fault-only observer to a detached task (an abandoned factory or a background completion) so its
    // exception is logged rather than lost. Task<T?> upcasts to Task, so both call shapes share this one observer.
    private void _ObserveFaultedTask(Task task, string key)
    {
        _ = task.ContinueWith(
            faulted =>
                // Log the inner exception's type, not the AggregateException wrapper a faulted Task carries, so the
                // {ExceptionType} field matches the bare-exception call sites in the Observe* completion paths.
                _logger.LogCacheBackgroundCompletionFailed(
                    faulted.Exception!,
                    key,
                    (faulted.Exception!.InnerException ?? faulted.Exception!).GetType().Name
                ),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default
        );
    }

    // Companion to _ObserveFaultedTask: when a hard-timed-out, non-cooperative factory ignores cancellation and
    // later completes successfully, the result is discarded (the caller already returned). The OnlyOnRanToCompletion
    // predicate is disjoint from the fault observer's OnlyOnFaulted, so both can be attached without interfering.
    private void _ObserveDiscardedSuccess(Task task, string key)
    {
        _ = task.ContinueWith(
            static (_, state) =>
            {
                var (logger, cacheKey) = ((ILogger, string))state!;
                logger.LogCacheFactoryDiscardedSuccess(cacheKey);
            },
            (_logger, key),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion,
            TaskScheduler.Default
        );
    }

    // The validation rules live in CacheEntryStamps so the coordinator and the providers' direct
    // options-based upserts always agree; keep this thin wrapper for call-site brevity.
    private static void _ValidateOptions(CacheEntryOptions options)
    {
        CacheEntryStamps.ValidateOptions(options);
    }

    private enum FactoryTimeoutKind
    {
        None,
        Soft,
        Hard,
    }

    [StructLayout(LayoutKind.Auto)]
    private readonly record struct FactoryTimeoutSelection(FactoryTimeoutKind Kind, TimeSpan Timeout);

    [StructLayout(LayoutKind.Auto)]
    private readonly struct FactoryRunResult<T>
    {
        private FactoryRunResult(
            T? value,
            Task<T?>? runningTask,
            CancellationTokenSource? internalCancellationTokenSource
        )
        {
            Value = value;
            RunningTask = runningTask;
            InternalCancellationTokenSource = internalCancellationTokenSource;
        }

        public T? Value { get; }

        public Task<T?>? RunningTask { get; }

        public CancellationTokenSource? InternalCancellationTokenSource { get; }

        [MemberNotNullWhen(true, nameof(RunningTask))]
        public bool IsTimedOut => RunningTask is not null;

        // A soft timeout transfers the internal CTS to the caller so the factory can complete in the background;
        // a hard timeout cancels and discards it (null). The CTS presence is therefore the soft/hard discriminant.
        [MemberNotNullWhen(true, nameof(RunningTask), nameof(InternalCancellationTokenSource))]
        public bool IsSoftTimeout => InternalCancellationTokenSource is not null;

        public static FactoryRunResult<T> Completed(T? value)
        {
            return new(value, runningTask: null, internalCancellationTokenSource: null);
        }

        public static FactoryRunResult<T> TimedOut(
            Task<T?> runningTask,
            CancellationTokenSource? internalCancellationTokenSource
        )
        {
            return new(value: default, runningTask, internalCancellationTokenSource);
        }
    }

    // Wraps a simple Func<CancellationToken, ValueTask<T?>> so the simple GetOrAddAsync overload can form a
    // delegate from an instance method rather than a capturing lambda. The struct is boxed once (for the delegate
    // target), but the compiler-generated display class and its factory capture are eliminated — one fewer heap
    // object on every simple-factory cache miss.
    private readonly struct SimpleFactoryAdapter<T>(Func<CancellationToken, ValueTask<T?>> factory)
    {
        public async ValueTask<CacheFactoryResult<T>> InvokeAsync(
            CacheFactoryContext<T> context,
            CancellationToken cancellationToken
        )
        {
            return context.Modified(await factory(cancellationToken).ConfigureAwait(false));
        }
    }
}

internal static partial class FactoryCacheCoordinatorLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "CacheFailSafeActivated",
        Level = LogLevel.Warning,
        Message = "Cache fail-safe activated for key {Key}; serving stale value after factory exception {ExceptionType}."
    )]
    internal static partial void LogFailSafeActivated(this ILogger logger, string key, string exceptionType);

    [LoggerMessage(
        EventId = 2,
        EventName = "CacheFailSafeRestampFailed",
        Level = LogLevel.Warning,
        Message = "Cache fail-safe restamp failed for key {Key}; stale value will still be returned, but the "
            + "throttle window was not persisted so the factory may be retried sooner than expected."
    )]
    internal static partial void LogFailSafeRestampFailed(this ILogger logger, Exception exception, string key);

    [LoggerMessage(
        EventId = 3,
        EventName = "CacheStoreReadFailed",
        Level = LogLevel.Debug,
        Message = "Cache store read failed for key {Key}; treating it as a cache miss."
    )]
    internal static partial void LogCacheStoreReadFailed(this ILogger logger, Exception exception, string key);

    [LoggerMessage(
        EventId = 4,
        EventName = "CacheFactoryTimedOut",
        Level = LogLevel.Warning,
        Message = "Cache factory timeout fired for key {Key}; kind={TimeoutKind}, limit={Timeout}."
    )]
    internal static partial void LogCacheFactoryTimedOut(
        this ILogger logger,
        string key,
        string timeoutKind,
        TimeSpan timeout
    );

    [LoggerMessage(
        EventId = 5,
        EventName = "CacheBackgroundCompletionSucceeded",
        Level = LogLevel.Debug,
        Message = "Cache background completion succeeded for key {Key}."
    )]
    internal static partial void LogCacheBackgroundCompletionSucceeded(this ILogger logger, string key);

    [LoggerMessage(
        EventId = 6,
        EventName = "CacheBackgroundCompletionFailed",
        Level = LogLevel.Warning,
        Message = "Cache background completion failed for key {Key}; exception={ExceptionType}."
    )]
    internal static partial void LogCacheBackgroundCompletionFailed(
        this ILogger logger,
        Exception exception,
        string key,
        string exceptionType
    );

    [LoggerMessage(
        EventId = 7,
        EventName = "CacheSoftTimeoutInert",
        Level = LogLevel.Warning,
        Message = "Cache factory soft timeout {Timeout} is configured for key {Key}, but fail-safe is disabled; the soft timeout is inert."
    )]
    internal static partial void LogCacheSoftTimeoutInert(this ILogger logger, string key, TimeSpan timeout);

    [LoggerMessage(
        EventId = 14,
        EventName = "CacheSoftTimeoutInertCapReached",
        Level = LogLevel.Warning,
        Message = "Cache soft-timeout inert-warning suppression cap reached ({Cap} keys); {SuppressedCount} further "
            + "inert keys have been suppressed. This notice re-emits periodically while the misconfiguration persists."
    )]
    internal static partial void LogCacheSoftTimeoutInertCapReached(this ILogger logger, int cap, long suppressedCount);

    [LoggerMessage(
        EventId = 8,
        EventName = "CacheSlidingExpirationRearmFailed",
        Level = LogLevel.Debug,
        Message = "Cache sliding-expiration re-arm failed for key {Key}; the cached value will still be returned."
    )]
    // Named "Coordinator…" (not the bare "LogSlidingExpirationRearmFailed") to avoid extension-method ambiguity
    // with provider log classes (e.g. RedisCacheLog) now that the provider assemblies see Core internals via
    // InternalsVisibleTo.
    internal static partial void LogCoordinatorSlidingExpirationRearmFailed(
        this ILogger logger,
        Exception exception,
        string key
    );

    [LoggerMessage(
        EventId = 9,
        EventName = "CacheEagerRefreshSucceeded",
        Level = LogLevel.Debug,
        Message = "Cache eager refresh succeeded for key {Key}."
    )]
    internal static partial void LogEagerRefreshSucceeded(this ILogger logger, string key);

    [LoggerMessage(
        EventId = 10,
        EventName = "CacheEagerRefreshFailed",
        Level = LogLevel.Warning,
        Message = "Cache eager refresh failed for key {Key}; exception={ExceptionType}. The entry stays fresh until natural expiry."
    )]
    internal static partial void LogEagerRefreshFailed(
        this ILogger logger,
        Exception exception,
        string key,
        string exceptionType
    );

    [LoggerMessage(
        EventId = 11,
        EventName = "CacheEagerRefreshSkipped",
        Level = LogLevel.Debug,
        Message = "Cache eager refresh skipped for key {Key}: the gate write failed; the entry stays fresh and re-triggerable."
    )]
    internal static partial void LogEagerRefreshSkipped(this ILogger logger, Exception exception, string key);

    [LoggerMessage(
        EventId = 12,
        EventName = "CacheFactoryLockReleaseFailed",
        Level = LogLevel.Warning,
        Message = "Cache distributed factory-lock release failed for key {Key}; the lease TTL is the backstop and "
            + "other nodes may be delayed until it expires."
    )]
    internal static partial void LogCacheFactoryLockReleaseFailed(this ILogger logger, Exception exception, string key);

    [LoggerMessage(
        EventId = 13,
        EventName = "CacheFactoryLockAcquireFailed",
        Level = LogLevel.Warning,
        Message = "Cache distributed factory-lock acquire failed for key {Key}; serving stale value after lock "
            + "provider exception {ExceptionType}."
    )]
    internal static partial void LogCacheFactoryLockAcquireFailed(
        this ILogger logger,
        Exception exception,
        string key,
        string exceptionType
    );

    [LoggerMessage(
        EventId = 15,
        EventName = "CacheFactoryWriteLostToConcurrentWrite",
        Level = LogLevel.Debug,
        Message = "Cache factory result for key {Key} was not persisted: a concurrent write changed the entry under "
            + "the lock; the value was returned to the caller and the next read will recompute."
    )]
    internal static partial void LogCacheFactoryWriteLostToConcurrentWrite(this ILogger logger, string key);

    [LoggerMessage(
        EventId = 16,
        EventName = "CacheFactoryDiscardedSuccess",
        Level = LogLevel.Debug,
        Message = "Cache factory for key {Key} completed after a hard timeout but its result was discarded; the "
            + "factory ignored cancellation and the wasted work was thrown away."
    )]
    internal static partial void LogCacheFactoryDiscardedSuccess(this ILogger logger, string key);

    [LoggerMessage(
        EventId = 17,
        EventName = "CacheEagerRefreshAbandonedGateEntryLost",
        Level = LogLevel.Debug,
        Message = "Cache eager refresh abandoned for key {Key}: the post-gate re-read returned no live entry (the key "
            + "was concurrently removed or the re-read failed), so the eager write is dropped rather than resurrecting "
            + "the key; natural expiry and the next read take over."
    )]
    internal static partial void LogEagerRefreshAbandonedGateEntryLost(this ILogger logger, string key);
}
