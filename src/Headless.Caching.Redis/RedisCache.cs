// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Runtime.ExceptionServices;
using System.Text;
using Headless.Caching.Scripts;
using Headless.Checks;
using Headless.Redis;
using Headless.Serializer;
using Headless.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Headless.Caching;

/// <summary>Redis cache implementation with atomic operations and cluster support.</summary>
/// <remarks>
/// <para>
/// <b>Cancellation Token Behavior:</b> Cancellation is checked at the start of each operation.
/// Once a batch operation begins (e.g., <see cref="UpsertAllAsync{T}"/>, <see cref="RemoveAllAsync"/>),
/// it will complete atomically without further cancellation checks. This ensures consumers don't
/// observe partial results from batch operations.
/// </para>
/// <para>
/// Exception: <see cref="RemoveByPrefixAsync"/> and <see cref="GetAllKeysByPrefixAsync"/> use streaming
/// SCAN and support cancellation during iteration since they may process unbounded key sets.
/// </para>
/// </remarks>
public sealed class RedisCache(
    ISerializer serializer,
    TimeProvider timeProvider,
    RedisCacheOptions cacheOptions,
    [FromKeyedServices(RedisCacheServiceKeys.ScriptsLoader)] HeadlessRedisScriptsLoader scriptsLoader,
    ILogger<RedisCache>? logger = null,
    ICacheFactoryLockProvider? factoryLockProvider = null,
    CacheInstrumentationConfig? instrumentation = null,
    CacheEventsConfig? eventsConfig = null
)
    : IRemoteCache,
        IDurableTagMarkerReader,
        IFactoryCacheStore,
        ISnapshotSlidingCacheStore,
        ISeedableTagMarkerCache,
        ISequencedCacheFlush,
        IBufferCache,
        IDisposable
{
    /// <summary>Legacy null sentinel retained only for raw pre-envelope payloads and collection entries.</summary>
    private static readonly RedisValue _NullValue = "@@NULL";

    // Single source of truth for the null-sentinel bytes: the lease/memory read paths compare against these
    // instead of a hand-copied "@@NULL"u8 literal, so the sentinel can never drift between the RedisValue writers
    // (which store _NullValue) and the byte-level readers. Derived once from _NullValue at type init.
    private static readonly byte[] _NullValueBytes = (byte[])_NullValue!;
    private const int _BatchSize = 250;

    // Caps the per-hash-slot commands a cluster bulk call keeps in flight. Sending every slot at once on a huge
    // call queues enough work behind the multiplexer to hit command timeouts.
    private const int _MaxInFlightSlotCommands = 16;

    // Bounds how often TryInsertAsync retries when writers keep replacing or removing a key it judged logically
    // absent; past it the insert reports the key present, which an insert-if-absent caller already handles.
    private const int _MaxInsertOverDeadEntryAttempts = 3;

    // Redis glob metacharacters (stringmatchlen): '\\' escapes the next character, so each is matched literally.
    private static readonly SearchValues<char> _GlobSpecialCharacters = SearchValues.Create("*?[]\\");

    /// <summary>
    /// Reserved namespace segment for Family-2 per-tag invalidation markers: each tag's last-invalidation
    /// timestamp (Unix-ms string) lives at <c>{KeyPrefix}\0__tag:{tag}</c>. One key per tag, so tag invalidation
    /// works on Redis Cluster. The leading NUL (<c>\0</c>) keeps markers in a namespace a normal consumer key
    /// cannot reach: consumer keys flow through <see cref="_GetKey"/> (KeyPrefix + caller key) and ordinary cache
    /// keys do not embed a NUL byte, so an ordinary consumer key such as <c>__tag:x</c> does not collide with a
    /// marker. Consumer keys are NOT sanitized for NUL bytes (key-content validation is delegated to callers), so
    /// this guards against accidental collisions, not a deliberately NUL-prefixed key (see issue #555).
    /// </summary>
    private const string _TagMarkerNamespace = "\0__tag:";

    /// <summary>
    /// Reserved key for the Family-2 global clear-generation marker (Unix-ms string) at <c>{KeyPrefix}\0__clear</c>.
    /// Bumped by <c>ClearAsync</c>; compared on every read. The leading NUL (<c>\0</c>) keeps it in the same
    /// unreachable namespace as the tag markers, so an ordinary consumer key such as <c>__clear</c> does not
    /// collide with it (accidental collisions only — a deliberately NUL-prefixed key is not guarded; see #555).
    /// </summary>
    private const string _ClearMarkerSuffix = "\0__clear";

    /// <summary>
    /// Reserved key for the Family-2 global remove-generation marker (Unix-ms string) at <c>{KeyPrefix}\0__remove</c>.
    /// Bumped by the logical <c>FlushAsync</c>; compared on every read. Entries born before it read as a hard miss
    /// with no fail-safe reserve (distinct from the clear marker, which preserves reserves). The leading NUL
    /// (<c>\0</c>) keeps it in the same unreachable namespace, so an ordinary consumer key such as <c>__remove</c>
    /// does not collide with it (accidental collisions only; see #555).
    /// </summary>
    private const string _RemoveMarkerSuffix = "\0__remove";

    private readonly ILogger _logger = logger ?? NullLogger<RedisCache>.Instance;
    private readonly string _keyPrefix = cacheOptions.KeyPrefix ?? "";

    // Process-local marker cache for Family-2 logical tag-version invalidation. Each entry is the resolved
    // marker (Unix-ms; long.MinValue = "absent in Redis") plus the monotonic tick at which it was fetched, so a
    // read can reuse it within options.TagMarkerRefreshWindow instead of hitting Redis. The cache is refreshed
    // lazily on the read path (pipelined MGET for stale/missing tag markers).
    private readonly ConcurrentDictionary<string, (long MarkerMs, long FetchedTicks)> _markerCache = new(
        StringComparer.Ordinal
    );

    // Bound _markerCache (#547). Never-invalidated (absent) snapshots are fully re-derivable from Redis, so evicting
    // one is behavior-preserving: a later read re-fetches an identical marker. Raised invalidation markers are NOT
    // re-derivable — each is this node's raise-only floor (review #5), the only thing that keeps
    // previously-invalidated entries invalidated if Redis drops the durable no-TTL marker key under an allkeys-*
    // maxmemory policy — so the age-prune pins them and only the size cap may surrender them (accepted narrow
    // window). The O(cache) scan is throttled to at most once per refresh window and single-flighted via
    // _markerCachePruneRunning so it never piles up on the hot read path.
    private const int _MarkerCacheStaleMultiplier = 8;
    private const int _MarkerCacheMaxEntries = 100_000;
    private long _lastMarkerCachePruneTicks = long.MinValue;
    private int _markerCachePruneRunning;

    // Cached clear-generation marker: MarkerMs (long.MinValue = absent) and the fetch tick, stored as two separate
    // long fields read/written individually (not a single reference cell). A torn read across the two at worst
    // forces an extra marker refresh, which is harmless, so no lock or atomic swap is used.
    private long _clearMarkerMs = long.MinValue;
    private long _clearMarkerFetchedTicks = long.MinValue;

    // Cached remove-generation marker (logical FlushAsync). Same shape and refresh-window semantics as the clear
    // marker; an entry older than this reads as a hard miss with no fail-safe reserve.
    private long _removeMarkerMs = long.MinValue;
    private long _removeMarkerFetchedTicks = long.MinValue;

    // Sets and counters keep Redis's own formats, so they carry no birth time to compare with those markers. A write
    // stamps them with this generation instead, a clear or flush raises it, and one with an older stamp reads as absent.
    private long _nativeFlushGeneration = long.MinValue;
    private const long _MarkerAbsent = long.MinValue;

    private static readonly Lazy<RedisKey> _CountModeKey = new(() =>
        (RedisKey)$"{RedisNativeGenerationKey.ForKey(_RemoveMarkerSuffix, slot: -1)}:count-mode"
    );

    private static readonly RedisValue _CountFixedMetadata = "fixed";
    private static readonly RedisValue _CountVariableMetadata = "variable";
    private static readonly TimeSpan _CountFixedMetadataLifetime = TimeSpan.FromMinutes(1);

    /// <inheritdoc />
    public CacheEntryOptions? DefaultEntryOptions { get; } = cacheOptions.DefaultEntryOptions;

    private readonly string _cacheName = string.IsNullOrEmpty(cacheOptions.CacheName)
        ? CachingDiagnostics.DefaultCacheName
        : cacheOptions.CacheName;

    private readonly FactoryCacheCoordinator _coordinator = new(
        timeProvider,
        logger,
        factoryLockProvider,
        string.IsNullOrEmpty(cacheOptions.CacheName) ? CachingDiagnostics.DefaultCacheName : cacheOptions.CacheName,
        CachingMetrics.TierL2,
        instrumentation?.IncludeKeyInTraces ?? false,
        eventsConfig
    );

    /// <inheritdoc />
    public ICacheEvents Events => _coordinator.EventsHub;

    // A single Lazy<bool> keeps the check-and-set atomic instead of two volatile flags.
    private readonly Lazy<bool> _supportsMsetExLazy = new(() =>
        _DetectMsetexSupport(cacheOptions.ConnectionMultiplexer)
    );

    private const int _TopologyUnknown = 0;
    private const int _TopologyStandalone = 1;
    private const int _TopologyCluster = 2;

    // Only a server that is connected reports its real ServerType, so the topology stays unknown (and is probed
    // again on the next call) until one is. Caching an answer read while every endpoint was down would pin a
    // cluster to the single-slot code paths for the process lifetime, failing every multi-key command.
    private int _topology = _TopologyUnknown;
    private readonly IDatabase _database = cacheOptions.ConnectionMultiplexer.GetDatabase();

    private readonly Lazy<(RedisKey[] Read, RedisKey[] ReadBeforeMutation, RedisKey[] Write)> _nativeFlushKeys = new(
        () =>
        {
            var marker = (RedisKey)string.Concat(cacheOptions.KeyPrefix, _RemoveMarkerSuffix);
            var generation = RedisNativeGenerationKey.ForKey(
                marker,
                cacheOptions.ConnectionMultiplexer.HashSlot(marker)
            );
            // The generation key's synthetic hash tag keeps the origin hash in the same slot.
            var origins = (RedisKey)$"{generation}:origins";
            RedisKey[] read = [marker, generation];
            // The unprefixed flush and count indicators share a cluster slot, so native writes can sample both at once.
            var readBeforeMutation = string.IsNullOrEmpty(cacheOptions.KeyPrefix)
                ? [marker, generation, _CountModeKey.Value]
                : read;
            return (read, readBeforeMutation, [marker, generation, origins]);
        }
    );

    private bool IsCluster
    {
        get
        {
            var topology = Volatile.Read(ref _topology);

            if (topology is not _TopologyUnknown)
            {
                return topology is _TopologyCluster;
            }

            topology = _DetectTopology(cacheOptions.ConnectionMultiplexer);

            if (topology is _TopologyUnknown)
            {
                // Nothing is connected: this call fails or waits in the multiplexer's backlog either way, and the
                // next call asks again.
                return false;
            }

            Volatile.Write(ref _topology, topology);

            return topology is _TopologyCluster;
        }
    }

    private static int _DetectTopology(IConnectionMultiplexer connectionMultiplexer)
    {
        var topology = _TopologyUnknown;

        foreach (var endpoint in connectionMultiplexer.GetEndPoints())
        {
            var server = connectionMultiplexer.GetServer(endpoint);

            if (!server.IsConnected)
            {
                continue;
            }

            if (server.ServerType is ServerType.Cluster)
            {
                return _TopologyCluster;
            }

            topology = _TopologyStandalone;
        }

        return topology;
    }

    /// <inheritdoc />
    public async ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        string key,
        Func<CancellationToken, ValueTask<T?>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(factory);

        cancellationToken.ThrowIfCancellationRequested();

        return await _coordinator.GetOrAddAsync(this, key, factory, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<CacheValue<T>> GetOrAddAsync<T>(
        string key,
        Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(factory);

        cancellationToken.ThrowIfCancellationRequested();

        return await _coordinator.GetOrAddAsync(this, key, factory, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask RefreshAsync(string key, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var redisKey = _GetKey(key);

        try
        {
            // Read only the fixed header plus the sliding field (its first optional section) — never the value
            // payload. For a large session entry this re-arms the TTL without transferring the whole value.
            var headerBytes = await _database
                .StringGetRangeAsync(
                    redisKey,
                    0,
                    RedisCacheEntryFrame.HeaderLength + sizeof(long) - 1,
                    cacheOptions.ReadMode
                )
                .ConfigureAwait(false);

            if (
                !RedisCacheEntryFrame.TryDecodeHeader(((byte[]?)headerBytes).AsSpan(), out var header)
                || header.SlidingExpiration is not { } slidingExpiration
                || header.PhysicalExpiresAt is not { } physicalExpiresAt
            )
            {
                return;
            }

            var now = timeProvider.GetUtcNow().UtcDateTime;

            if (_IsExpired(physicalExpiresAt, now))
            {
                return;
            }

            if (header.HasTags)
            {
                // A tagged entry needs its full tag list to resolve per-tag invalidation markers, which the
                // header prefix does not carry — fall back to the full-value read for correctness.
                await _RefreshSlidingFromFullFrameAsync(redisKey, now).ConfigureAwait(false);

                return;
            }

            // Untagged: only the global clear/remove markers (resolved in-process) can invalidate the entry.
            var newestMarker = await _ResolveNewestMarkerAsync(tags: null).ConfigureAwait(false);

            if (CacheTagInvalidation.IsInvalidated(header.CreatedAt, newestMarker))
            {
                return;
            }

            await _RearmSlidingTtlAsync(redisKey, slidingExpiration, physicalExpiresAt, now, header.LogicalExpiresAt)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!FactoryCacheCoordinator.IsCallerCancellation(exception, cancellationToken))
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogSlidingExpirationRefreshFailed(exception, redisKey);
            }
        }
    }

    // Fallback for the rare tagged sliding entry: the header-only read cannot recover the tag list, so read the
    // full frame and resolve per-tag invalidation markers before re-arming.
    private async ValueTask _RefreshSlidingFromFullFrameAsync(RedisKey redisKey, DateTime now)
    {
        var redisValue = await _database.StringGetAsync(redisKey, cacheOptions.ReadMode).ConfigureAwait(false);

        if (!redisValue.HasValue)
        {
            return;
        }

        var frame = RedisCacheEntryFrame.Decode(redisValue);

        if (!frame.IsFramed || frame.SlidingExpiration is null || _IsExpired(frame.PhysicalExpiresAt, now))
        {
            return;
        }

        var newestMarker = await _ResolveNewestMarkerAsync(frame.Tags).ConfigureAwait(false);

        if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker))
        {
            return;
        }

        await _TryRearmSlidingEntryAsync(redisKey, frame, now).ConfigureAwait(false);
    }

    #region Update

    public async ValueTask<bool> UpsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationUpsert, CachingMetrics.TierL2);

        // Fire Set only after the write reports success: a zero/negative expiration deletes the key and returns
        // false, and must NOT be reported as a Set (Codex P2).
        var written = await _SetInternalAsync(_GetKey(key), value, expiration).ConfigureAwait(false);

        if (written)
        {
            _coordinator.EventsHub.OnSet(key);
        }

        return written;
    }

    /// <inheritdoc />
    public async ValueTask<bool> UpsertEntryAsync<T>(
        string key,
        T? value,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var persisted = await this.UpsertEntryAsync(key, value, options, timeProvider, cancellationToken)
            .ConfigureAwait(false);

        // Set is reported only when an entry was actually retained — not an immediate-expiry eviction
        // (non-positive Duration) nor a write that skips the distributed tier (SkipDistributedCacheWrite).
        if (persisted && options.Duration > TimeSpan.Zero)
        {
            _coordinator.EventsHub.OnSet(key);
        }

        return true;
    }

    public async ValueTask<int> UpsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(value);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (value.Count is 0)
        {
            return 0;
        }

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAllAsync(value.Keys, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        expiration = _NormalizeExpiration(expiration);

        // Validate keys and serialize values upfront
        var pairs = new KeyValuePair<RedisKey, RedisValue>[value.Count];
        var index = 0;
        var now = timeProvider.GetUtcNow();

        foreach (var kvp in value)
        {
            Argument.IsNotNullOrEmpty(kvp.Key);
            pairs[index++] = new KeyValuePair<RedisKey, RedisValue>(
                _GetKey(kvp.Key),
                _ToFramedRedisValue(kvp.Value, expiration, now)
            );
        }

        int writtenCount;

        if (IsCluster)
        {
            var slotBuckets = _GroupBySlot(pairs, static pair => pair.Key);
            var slotWrites = new List<Func<Task<int>>>(slotBuckets.Count);

            // Slot writes overlap up to the in-flight cap, so a batch costs a few round-trip waves instead of one
            // round trip per slot. On a failing slot the others are still written before the exception surfaces.
            foreach (var bucket in slotBuckets.Values)
            {
                slotWrites.Add(() => _SetAllInternalAsync([.. bucket], expiration));
            }

            var slotCounts = await Task.WhenAllBoundedAsync(slotWrites, _MaxInFlightSlotCommands).ConfigureAwait(false);
            writtenCount = slotCounts.Sum();
        }
        else
        {
            writtenCount = await _SetAllInternalAsync(pairs, expiration).ConfigureAwait(false);
        }

        // MSET/MSETEX writes are atomic per batch, so a full count means every input key was written; emit one Set
        // per caller key on full success. Partial-failure key attribution is not recoverable from the aggregate
        // count, so nothing is emitted in that rare case. Gate the extra keyspace pass on any subscriber.
        if (writtenCount == value.Count && _coordinator.EventsHub.HasSetSubscribers)
        {
            foreach (var writtenKey in value.Keys)
            {
                _coordinator.EventsHub.OnSet(writtenKey);
            }
        }

        return writtenCount;
    }

    public async ValueTask<bool> TryInsertAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var redisKey = _GetKey(key);

        for (var attempt = 1; ; attempt++)
        {
            if (await _SetInternalAsync(redisKey, value, expiration, When.NotExists).ConfigureAwait(false))
            {
                return true;
            }

            // SET NX refuses any physically present key, but a logical clear, flush, or tag removal, and a logical
            // expiry inside the fail-safe reserve, leave keys every read already reports as absent. Insert-if-absent
            // must agree with those reads, so such an entry is overwritten, and only while it still holds the exact
            // bytes judged dead: a live entry another writer stores in between wins.
            RedisValue current;

            try
            {
                current = await _database.StringGetAsync(redisKey).ConfigureAwait(false);
            }
            catch (RedisServerException exception) when (_KeyHoldsSet(exception))
            {
                if (!await _TryDropDeadSetAsync(redisKey, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }

                current = RedisValue.Null;
            }

            if (current.IsNull)
            {
                // Removed between the two calls, or a dead set dropped just now: the next SET NX decides.
                if (attempt < _MaxInsertOverDeadEntryAttempts)
                {
                    continue;
                }

                return false;
            }

            if (
                await _IsLogicallyPresentAsync(
                        redisKey,
                        (ReadOnlyMemory<byte>)current,
                        CommandFlags.DemandMaster,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                return false;
            }

            if (
                await _OverwriteIfUnchangedAsync(redisKey, current, value, expiration, cancellationToken)
                    .ConfigureAwait(false)
            )
            {
                return true;
            }

            if (attempt >= _MaxInsertOverDeadEntryAttempts)
            {
                // Writers keep racing on the key; reporting it present is the safe answer for insert-if-absent.
                return false;
            }
        }
    }

    public async ValueTask<int> TryInsertAllAsync<T>(
        IDictionary<string, T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(value);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (value.Count is 0)
        {
            return 0;
        }

        expiration = _NormalizeExpiration(expiration);

        var items = new (string CallerKey, RedisKey RedisKey, T Value, RedisValue FramedValue)[value.Count];
        var index = 0;
        var now = timeProvider.GetUtcNow();

        foreach (var kvp in value)
        {
            Argument.IsNotNullOrEmpty(kvp.Key);
            items[index++] = (kvp.Key, _GetKey(kvp.Key), kvp.Value, _ToFramedRedisValue(kvp.Value, expiration, now));
        }

        if (IsCluster)
        {
            var slotBuckets = _GroupBySlot(items, static item => item.RedisKey);
            var slotWrites = new List<Func<Task<int>>>(slotBuckets.Count);

            foreach (var bucket in slotBuckets.Values)
            {
                slotWrites.Add(() => _TryInsertAllSlotAsync([.. bucket], expiration, cancellationToken));
            }

            var slotCounts = await Task.WhenAllBoundedAsync(slotWrites, _MaxInFlightSlotCommands).ConfigureAwait(false);
            return slotCounts.Sum();
        }

        return await _TryInsertAllSlotAsync(items, expiration, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> _TryInsertAllSlotAsync<T>(
        (string CallerKey, RedisKey RedisKey, T Value, RedisValue FramedValue)[] items,
        TimeSpan? expiration,
        CancellationToken cancellationToken
    )
    {
        var keys = new RedisKey[items.Length * 2];
        var args = new RedisValue[items.Length + 1];
        args[0] = _FrameTtl(expiration);

        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            keys[i] = item.RedisKey;
            keys[items.Length + i] = _NativeGenerationKey(item.RedisKey);
            args[i + 1] = item.FramedValue;
        }

        var result = await _database
            .ScriptEvaluateAsync(NativeGenerationScript.InsertFrames, keys, args)
            .ConfigureAwait(false);

        var rejected = (RedisResult[]?)result;

        if (rejected is not { Length: > 0 })
        {
            return items.Length;
        }

        var insertedCount = items.Length - rejected.Length;

        // Batch-read the physically present keys in this slot to distinguish live entries from logically dead ones
        // (fail-safe reserve, logical clear/flush, or tag invalidation).
        var rejectedKeys = new RedisKey[rejected.Length];

        for (var r = 0; r < rejected.Length; r++)
        {
            rejectedKeys[r] = items[(int)rejected[r] - 1].RedisKey;
        }

        var currentValues = await _database
            .StringGetAsync(rejectedKeys, CommandFlags.DemandMaster)
            .ConfigureAwait(false);

        for (var r = 0; r < rejected.Length; r++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var item = items[(int)rejected[r] - 1];
            var current = currentValues[r];

            if (current.IsNull)
            {
                if (
                    await TryInsertAsync(item.CallerKey, item.Value, expiration, cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    insertedCount++;
                }

                continue;
            }

            if (
                await _IsLogicallyPresentAsync(
                        item.RedisKey,
                        (ReadOnlyMemory<byte>)current,
                        CommandFlags.DemandMaster,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                continue;
            }

            if (
                await _OverwriteIfUnchangedAsync(item.RedisKey, current, item.Value, expiration, cancellationToken)
                    .ConfigureAwait(false)
                || await TryInsertAsync(item.CallerKey, item.Value, expiration, cancellationToken).ConfigureAwait(false)
            )
            {
                insertedCount++;
            }
        }

        return insertedCount;
    }

    private async ValueTask<bool> _OverwriteIfUnchangedAsync<T>(
        RedisKey redisKey,
        RedisValue current,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken
    )
    {
        var now = timeProvider.GetUtcNow();
        var expiresAt = _GetExpirationDateTime(_NormalizeExpiration(expiration), now);

        // #580 zero-concat write: the using scope extends past the EVALSHA await because the pooled payload
        // buffer backs the outgoing value until the command is written to the socket.
        using var framed = _EncodeFramedWrite(
            value,
            isNull: value is null,
            logicalExpiresAt: expiresAt,
            physicalExpiresAt: expiresAt,
            slidingExpiration: null,
            createdAt: now.UtcDateTime
        );

        var expiresMs = _GetExpirationMilliseconds(expiration, now);
        var flushGeneration = !RedisCacheEntryFrame.Decode(current).IsFramed
            ? KnownNativeFlushGeneration
            : _MarkerAbsent;

        var redisResult = await scriptsLoader
            .EvaluateAsync(
                _database,
                CacheOverwriteIfUnchangedScriptDefinition.Instance,
                new
                {
                    key = redisKey,
                    generationKey = _NativeGenerationKey(redisKey),
                    flushGeneration = flushGeneration == _MarkerAbsent ? RedisValue.EmptyString : flushGeneration,
                    current,
                    value = framed.Value,
                    expires = expiresMs ?? RedisValue.EmptyString,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return (int)redisResult > 0;
    }

    public async ValueTask<bool> TryReplaceAsync<T>(
        string key,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var redisKey = _GetKey(key);

        // SET XX alone would replace an entry every read already reports as absent (logically cleared or expired).
        if (!await _KeyIsLogicallyPresentAsync(redisKey, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        return await _SetInternalAsync(redisKey, value, expiration, When.Exists).ConfigureAwait(false);
    }

    public async ValueTask<bool> TryReplaceIfEqualAsync<T>(
        string key,
        T? expected,
        T? value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return false;
        }

        // The script compares only the value segment, so it cannot see a clear, flush, or tag marker, or a logical
        // expiry: an entry every read reports absent must not match the expected value.
        if (!await _KeyIsLogicallyPresentAsync(_GetKey(key), cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var now = timeProvider.GetUtcNow();
        var normalizedExpiration = _NormalizeExpiration(expiration);
        var expiresAt = _GetExpirationDateTime(normalizedExpiration, now);

        // #580 zero-concat write: the using scope extends past the EVALSHA await because the pooled payload
        // buffer backs the outgoing value until the command is written to the socket.
        using var framed = _EncodeFramedWrite(
            value,
            isNull: value is null,
            logicalExpiresAt: expiresAt,
            physicalExpiresAt: expiresAt,
            slidingExpiration: null,
            createdAt: now.UtcDateTime
        );

        var expectedValue = _ToRedisValue(expected);

        var expiresMs = _GetExpirationMilliseconds(expiration, now);
        var expiresArg = expiresMs ?? RedisValue.EmptyString;

        var redisKey = (RedisKey)_GetKey(key);
        var redisResult = await scriptsLoader
            .EvaluateAsync(
                _database,
                CacheReplaceIfEqualScriptDefinition.Instance,
                new
                {
                    key = redisKey,
                    generationKey = _NativeGenerationKey(redisKey),
                    value = framed.Value,
                    expected = expectedValue,
                    expectedIsNull = expected is null ? 1 : 0,
                    expires = expiresArg,
                    headerLen = RedisCacheEntryFrame.HeaderLength,
                    nullValue = _NullValue,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return (int)redisResult > 0;
    }

    public async ValueTask<double> IncrementAsync(
        string key,
        double amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(amount), "The increment amount must be a finite number.", nameof(amount));
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // #18: thin delegation to shared numeric-script helper
        var raw = await _RunNumericScriptAsync(
                IncrementWithExpireScriptDefinition.Instance,
                key,
                amount,
                expiration,
                cancellationToken,
                isFloat: true
            )
            .ConfigureAwait(false);

        return double.Parse(raw.ToString(), CultureInfo.InvariantCulture);
    }

    public async ValueTask<long> IncrementAsync(
        string key,
        long amount,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // #18: thin delegation to shared numeric-script helper
        var raw = await _RunNumericScriptAsync(
                IncrementWithExpireScriptDefinition.Instance,
                key,
                amount,
                expiration,
                cancellationToken
            )
            .ConfigureAwait(false);

        return _ParseLongReply(raw);
    }

    public async ValueTask<double> SetIfHigherAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(value), "The value must be a finite number.", nameof(value));
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // #18: thin delegation to shared numeric-script helper
        var raw = await _RunNumericScriptAsync(
                SetIfHigherScriptDefinition.Instance,
                key,
                value,
                expiration,
                cancellationToken
            )
            .ConfigureAwait(false);

        return double.Parse(raw.ToString(), CultureInfo.InvariantCulture);
    }

    public async ValueTask<long> SetIfHigherAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // #18: thin delegation to shared numeric-script helper
        var raw = await _RunNumericScriptAsync(
                SetIfHigherScriptDefinition.Instance,
                key,
                value,
                expiration,
                cancellationToken
            )
            .ConfigureAwait(false);

        return _ParseLongReply(raw);
    }

    public async ValueTask<double> SetIfLowerAsync(
        string key,
        double value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsTrue(double.IsFinite(value), "The value must be a finite number.", nameof(value));
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // #18: thin delegation to shared numeric-script helper
        var raw = await _RunNumericScriptAsync(
                SetIfLowerScriptDefinition.Instance,
                key,
                value,
                expiration,
                cancellationToken
            )
            .ConfigureAwait(false);

        return double.Parse(raw.ToString(), CultureInfo.InvariantCulture);
    }

    public async ValueTask<long> SetIfLowerAsync(
        string key,
        long value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await RemoveAsync(key, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        // #18: thin delegation to shared numeric-script helper
        var raw = await _RunNumericScriptAsync(
                SetIfLowerScriptDefinition.Instance,
                key,
                value,
                expiration,
                cancellationToken
            )
            .ConfigureAwait(false);

        return _ParseLongReply(raw);
    }

    public async ValueTask<long> SetAddAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(value);
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        if (expiration is { Ticks: <= 0 })
        {
            await SetRemoveAsync(key, value, expiration, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var redisValues = new List<RedisValue>();

        // Relative ttl only: Redis derives the member score and the prune cutoff from its OWN clock inside the
        // script, so a skewed app clock cannot shift when these members expire. -1 means "never expires".
        // Round positive sub-millisecond spans up to 1 ms like every other Redis write path.
        var ttlMilliseconds = _GetExpirationMilliseconds(expiration, timeProvider.GetUtcNow()) ?? -1L;

        if (value is string stringValue)
        {
            redisValues.Add(_ToRedisValue(stringValue));
        }
        else
        {
            redisValues.AddRange(value.Where(v => v is not null).Select(_ToRedisValue));
        }

        if (redisValues.Count is 0)
        {
            return 0;
        }

        var redisKey = _GetKey(key);

        return await _RunSetMutationScriptAsync(
                redisKey,
                redisKey,
                [.. redisValues],
                operation: "add",
                ttlMilliseconds,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    #endregion

    #region Get

    public async ValueTask<CacheValue<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // #580: pooled-lease read — the value buffer is rented from the ArrayPool instead of allocated per GET.
        var redisKey = _GetKey(key);
        var lease = await _ReadStringLeaseAsync(redisKey, cacheOptions.ReadMode, cancellationToken)
            .ConfigureAwait(false);
        var result = await _LeaseToCacheValueAsync<T>(redisKey, lease, rearm: true, cancellationToken)
            .ConfigureAwait(false);

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationGet,
            result.HasValue ? CachingMetrics.OutcomeHit : CachingMetrics.OutcomeMiss,
            CachingMetrics.TierL2
        );

        if (result.HasValue)
        {
            _coordinator.EventsHub.OnHit(key, isStale: false);
        }
        else
        {
            _coordinator.EventsHub.OnMiss(key);
        }

        return result;
    }

    public async ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(cacheKeys);
        cancellationToken.ThrowIfCancellationRequested();

        var originalKeys = new List<string>();
        var redisKeys = new List<RedisKey>();

        foreach (var key in cacheKeys.Distinct(StringComparer.Ordinal))
        {
            Argument.IsNotNullOrEmpty(key);
            originalKeys.Add(key);
            redisKeys.Add(_GetKey(key));
        }

        if (redisKeys.Count is 0)
        {
            return ReadOnlyDictionary<string, CacheValue<T>>.Empty;
        }

        // One round-trip (or one per hash slot on a cluster) to fetch all raw values, gathered into a single
        // index-aligned array so the tag-marker prefetch and processing loop can run once over everything.
        var rawValues = await _BulkStringGetOrderedAsync([.. redisKeys]).ConfigureAwait(false);

        var now = timeProvider.GetUtcNow().UtcDateTime;

        // #12: decode all frames up-front so every entry's stale tag markers are fetched in ONE MGET (via
        // _PrefetchTagMarkersAsync) before the processing loop — previously the per-entry marker resolution
        // issued one MGET per tagged entry whose markers were stale, i.e. N sequential round-trips.
        var decodedFrames = new RedisCacheEntryFrame.DecodedFrame?[rawValues.Length];
        List<int>? nativeIndexes = null;

        for (var i = 0; i < rawValues.Length; i++)
        {
            if (rawValues[i].HasValue)
            {
                try
                {
                    var frame = RedisCacheEntryFrame.Decode(rawValues[i]);
                    decodedFrames[i] = frame;

                    if (!frame.IsFramed)
                    {
                        (nativeIndexes ??= []).Add(i);
                    }
                }
                catch (Exception e)
                {
                    _logger.LogDeserializationFailed(e, rawValues[i].Length(), typeof(T).FullName);
                    throw;
                }
            }
        }

        if (nativeIndexes is not null)
        {
            await _RefreshNativeSnapshotsAsync(redisKeys, rawValues, decodedFrames, nativeIndexes, cancellationToken)
                .ConfigureAwait(false);
        }

        // Warm _markerCache for every stale tag in one MGET so the per-entry _ResolveNewestMarkerAsync calls
        // below all hit the local cache without additional network I/O.
        await _PrefetchTagMarkersAsync(decodedFrames, now).ConfigureAwait(false);

        var result = new Dictionary<string, CacheValue<T>>(redisKeys.Count, StringComparer.Ordinal);
        long hits = 0;
        long misses = 0;

        for (var i = 0; i < originalKeys.Count; i++)
        {
            var rawValue = rawValues[i];

            // Mirror the previous _LeaseToCacheValueAsync contract: a missing key surfaces as NoValue so
            // every requested key is present in the result.
            var cacheValue = rawValue.HasValue
                ? await _DecodedToCacheValueAsync<T>(decodedFrames[i]!.Value, rawValue, now).ConfigureAwait(false)
                : CacheValue<T>.NoValue;

            result[originalKeys[i]] = cacheValue;

            if (cacheValue.HasValue)
            {
                hits++;
                _coordinator.EventsHub.OnHit(originalKeys[i], isStale: false);
            }
            else
            {
                misses++;
                _coordinator.EventsHub.OnMiss(originalKeys[i]);
            }
        }

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationGetAll,
            CachingMetrics.OutcomeHit,
            CachingMetrics.TierL2,
            hits
        );

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationGetAll,
            CachingMetrics.OutcomeMiss,
            CachingMetrics.TierL2,
            misses
        );

        return result.AsReadOnly();
    }

    /// <summary>
    /// Bulk-read conversion from an already-decoded frame: mirrors <see cref="_LeaseToCacheValueAsync{T}"/>
    /// with <c>rearm: false</c> (no sliding re-arm on bulk reads) but skips the redundant re-decode. Marker
    /// resolution hits the warm <see cref="_markerCache"/> populated by the batched
    /// <see cref="_PrefetchTagMarkersAsync"/>, so no extra Redis round-trip is paid per entry. (#12)
    /// </summary>
    private async ValueTask<CacheValue<T>> _DecodedToCacheValueAsync<T>(
        RedisCacheEntryFrame.DecodedFrame frame,
        RedisValue redisValue,
        DateTime now
    )
    {
        try
        {
            if (frame.IsFramed)
            {
                if (
                    _IsExpired(frame.PhysicalExpiresAt, now)
                    || (!frame.SlidingExpiration.HasValue && _IsExpired(frame.LogicalExpiresAt, now))
                )
                {
                    return CacheValue<T>.NoValue;
                }

                // Family-2 logical tag/clear invalidation: a direct read of an invalidated entry is a miss. The
                // physically present reserve is left in place so the coordinator can still serve it stale.
                var newestMarker = await _ResolveNewestMarkerAsync(frame.Tags).ConfigureAwait(false);

                if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker))
                {
                    return CacheValue<T>.NoValue;
                }

                if (frame.IsNull)
                {
                    return CacheValue<T>.Null;
                }

                var framedValue = _DeserializeValueSegment<T>(frame.ValueSegment);
                return new CacheValue<T>(framedValue, hasValue: true);
            }

            if (redisValue == _NullValue)
            {
                return CacheValue<T>.Null;
            }

            var value = _DeserializeUnframedValue<T>((ReadOnlyMemory<byte>)redisValue);
            return new CacheValue<T>(value, hasValue: true);
        }
        catch (Exception e)
        {
            _logger.LogDeserializationFailed(e, redisValue.Length(), typeof(T).FullName);
            throw;
        }
    }

    /// <inheritdoc/>
    public async ValueTask<IDictionary<string, CacheValueWithExpiration<T>>> GetAllWithExpirationAsync<T>(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(cacheKeys);
        cancellationToken.ThrowIfCancellationRequested();

        var originalKeys = new List<string>();
        var redisKeys = new List<RedisKey>();

        foreach (var key in cacheKeys.Distinct(StringComparer.Ordinal))
        {
            Argument.IsNotNullOrEmpty(key);
            originalKeys.Add(key);
            redisKeys.Add(_GetKey(key));
        }

        if (redisKeys.Count is 0)
        {
            return ReadOnlyDictionary<string, CacheValueWithExpiration<T>>.Empty;
        }

        // One round-trip: fetch all raw values. For framed entries the logical expiration is embedded in the
        // frame and decoded below without any additional network call. Sliding entries need the live Redis TTL
        // (the frame's logical is just a lower bound); those are collected and fetched in a single pipelined
        // batch — still O(1) network round-trips total.
        var rawValues = await _BulkStringGetOrderedAsync([.. redisKeys]).ConfigureAwait(false);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var result = new Dictionary<string, CacheValueWithExpiration<T>>(redisKeys.Count, StringComparer.Ordinal);

        // #10: Decode all frames up-front so we can batch-prefetch stale tag markers for all entries in ONE
        // MGET before the processing loop — previously _ResolveNewestMarkerAsync issued one MGET per entry
        // whose tags were stale, resulting in N sequential round-trips for N tagged entries.
        var decodedFrames = new RedisCacheEntryFrame.DecodedFrame?[rawValues.Length];
        List<int>? nativeIndexes = null;

        for (var i = 0; i < rawValues.Length; i++)
        {
            if (rawValues[i].HasValue)
            {
                try
                {
                    var frame = RedisCacheEntryFrame.Decode(rawValues[i]);
                    decodedFrames[i] = frame;

                    if (!frame.IsFramed)
                    {
                        (nativeIndexes ??= []).Add(i);
                    }
                }
                catch (Exception e)
                {
                    _logger.LogDeserializationFailed(e, rawValues[i].Length(), typeof(T).FullName);
                    throw;
                }
            }
        }

        if (nativeIndexes is not null)
        {
            await _RefreshNativeSnapshotsAsync(redisKeys, rawValues, decodedFrames, nativeIndexes, cancellationToken)
                .ConfigureAwait(false);
        }

        // Collect all unique tags from non-expired framed entries and prefetch their markers in one MGET.
        // After this call, _markerCache will contain fresh entries for every stale tag, so per-entry calls
        // to _ResolveNewestMarkerAsync below will all hit the local cache without additional network I/O.
        await _PrefetchTagMarkersAsync(decodedFrames, now).ConfigureAwait(false);

        // First pass: resolve marker checks + collect keys requiring live TTL probes.
        List<(int Index, RedisKey RedisKey, T? Value, bool HasFiniteTtl)>? slidingOrLegacyHits = null;

        for (var i = 0; i < originalKeys.Count; i++)
        {
            var rawValue = rawValues[i];

            if (!rawValue.HasValue)
            {
                continue;
            }

            try
            {
                var frame = decodedFrames[i]!.Value;

                if (frame.IsFramed)
                {
                    if (_IsExpired(frame.PhysicalExpiresAt, now))
                    {
                        continue;
                    }

                    // Family-2: a tag/clear-invalidated entry is a miss for direct mirror reads.
                    // Tag markers are now warm in _markerCache; this call incurs no extra RTT.
                    var newestMarker = await _ResolveNewestMarkerAsync(frame.Tags).ConfigureAwait(false);

                    if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker))
                    {
                        continue;
                    }

                    if (frame.SlidingExpiration.HasValue)
                    {
                        // Sliding: logical expiry is maintained by TTL re-arms; the frame's LogicalExpiresAt is a
                        // lower bound, not the live value. Collect for a single pipelined TTL batch below.
                        var hasFiniteTtl = frame.LogicalExpiresAt.HasValue;

                        if (!frame.IsNull)
                        {
                            var slidingValue = _DeserializeValueSegment<T>(frame.ValueSegment);
                            (slidingOrLegacyHits ??= []).Add((i, redisKeys[i], slidingValue, hasFiniteTtl));
                        }
                        else
                        {
                            // Null-sentinel sliding entry: still needs live TTL.
                            (slidingOrLegacyHits ??= []).Add((i, redisKeys[i], default, hasFiniteTtl));
                        }

                        continue;
                    }

                    if (_IsExpired(frame.LogicalExpiresAt, now))
                    {
                        continue;
                    }

                    var logicalRemaining = frame.LogicalExpiresAt?.Subtract(now);

                    CacheValue<T> cacheValue;

                    if (frame.IsNull)
                    {
                        cacheValue = CacheValue<T>.Null;
                    }
                    else
                    {
                        var framedValue = _DeserializeValueSegment<T>(frame.ValueSegment);
                        cacheValue = new CacheValue<T>(framedValue, hasValue: true);
                    }

                    result[originalKeys[i]] = new CacheValueWithExpiration<T>(cacheValue, logicalRemaining);
                }
                else
                {
                    // Non-framed (legacy) entry: no embedded expiration metadata — needs live TTL probe.
                    var legacyValue =
                        rawValue == _NullValue ? default : _DeserializeUnframedValue<T>((ReadOnlyMemory<byte>)rawValue);

                    (slidingOrLegacyHits ??= []).Add((i, redisKeys[i], legacyValue, HasFiniteTtl: false));
                }
            }
            catch (Exception e)
            {
                _logger.LogDeserializationFailed(e, rawValue.Length(), typeof(T).FullName);
                throw;
            }
        }

        // Second pass (optional): pipeline all TTL probes in one batch execution — one network round-trip for
        // all sliding/legacy entries regardless of count.
        if (slidingOrLegacyHits is { Count: > 0 })
        {
            var batch = _database.CreateBatch();
            var ttlTasks = new Task<TimeSpan?>[slidingOrLegacyHits.Count];

            for (var j = 0; j < slidingOrLegacyHits.Count; j++)
            {
                ttlTasks[j] = batch.KeyTimeToLiveAsync(slidingOrLegacyHits[j].RedisKey, cacheOptions.ReadMode);
            }

            batch.Execute();
            var ttlResults = await Task.WhenAll(ttlTasks).ConfigureAwait(false);

            for (var j = 0; j < slidingOrLegacyHits.Count; j++)
            {
                var (idx, _, val, hasFiniteTtl) = slidingOrLegacyHits[j];
                var ttl = ttlResults[j];

                // StackExchange.Redis maps both PTTL -1 (no expiry) and PTTL -2 (key missing) to null.
                // A sliding entry with a finite LogicalExpiresAt always carries a TTL, so null means it
                // expired or was deleted between pass 1 and this probe (miss). Legacy unframed entries
                // can legitimately be persistent, so null remains "no expiry".
                if (ttl is { Ticks: <= 0 } || (ttl is null && hasFiniteTtl))
                {
                    continue;
                }

                var cacheVal = val is null ? CacheValue<T>.Null : new CacheValue<T>(val, hasValue: true);

                // ttl is null  → persistent key, no expiry → Expiration = null (valid hit)
                // ttl.Value > 0 → remaining TTL → Expiration = ttl
                result[originalKeys[idx]] = new CacheValueWithExpiration<T>(cacheVal, expiration: ttl);
            }
        }

        return result.AsReadOnly();
    }

    public async ValueTask<IDictionary<string, CacheValue<T>>> GetByPrefixAsync<T>(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(prefix);

        var keys = await GetAllKeysByPrefixAsync(prefix, cancellationToken).ConfigureAwait(false);
        var entries = await GetAllAsync<T>(keys, cancellationToken).ConfigureAwait(false);

        if (entries.Count is 0)
        {
            return entries;
        }

        var live = new Dictionary<string, CacheValue<T>>(entries.Count, StringComparer.Ordinal);

        foreach (var (key, value) in entries)
        {
            if (value.HasValue)
            {
                live[key] = value;
            }
        }

        return live.AsReadOnly();
    }

    public async ValueTask<IReadOnlyList<string>> GetAllKeysByPrefixAsync(
        string prefix,
        CancellationToken cancellationToken = default
    )
    {
        // A non-empty, NUL-free prefix also keeps the scan off the reserved {KeyPrefix}\0__ marker keys.
        Argument.IsNotNullOrEmpty(prefix);
        cancellationToken.ThrowIfCancellationRequested();

        const int chunkSize = 2500;
        var pattern = _PrefixPattern(prefix);
        var stripLength = _keyPrefix.Length;
        var keys = new List<string>();

        var endpoints = cacheOptions.ConnectionMultiplexer.GetEndPoints();

        foreach (var endpoint in endpoints)
        {
            var server = cacheOptions.ConnectionMultiplexer.GetServer(endpoint);

            if (server.IsReplica)
            {
                continue;
            }

            await foreach (
                var key in server.KeysAsync(pattern: pattern, pageSize: chunkSize).WithCancellation(cancellationToken)
            )
            {
                keys.Add(stripLength == 0 ? key! : ((string)key!)[stripLength..]);
            }
        }

        return keys;
    }

    public async ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // Fetch the value rather than KeyExists: a fail-safe reserve keeps its Redis TTL aligned to PHYSICAL
        // expiration, so the key can still exist after its LOGICAL expiration. A key-existence check would
        // report such a logically-expired reserve as present; _LeaseIsLogicallyPresentAsync applies the same
        // logical-expiry rule the read methods use. Lease read (#580): only the header is inspected, so the
        // value bytes never become a per-call heap allocation.
        var redisKey = _GetKey(key);
        bool exists;

        try
        {
            var lease = await _database.StringGetLeaseAsync(redisKey, cacheOptions.ReadMode).ConfigureAwait(false);
            exists = await _LeaseIsLogicallyPresentAsync(redisKey, lease, cacheOptions.ReadMode, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (_KeyHoldsSet(exception))
        {
            exists = await _SetHasLiveMemberAsync(redisKey, cancellationToken).ConfigureAwait(false);
        }

        CachingMetrics.RecordRequest(
            _cacheName,
            CachingMetrics.OperationExists,
            exists ? CachingMetrics.OutcomeHit : CachingMetrics.OutcomeMiss,
            CachingMetrics.TierL2
        );

        if (exists)
        {
            _coordinator.EventsHub.OnHit(key, isStale: false);
        }
        else
        {
            _coordinator.EventsHub.OnMiss(key);
        }

        return exists;
    }

    public async ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var endpoints = cacheOptions.ConnectionMultiplexer.GetEndPoints();
        var primaries = new List<IServer>(endpoints.Length);
        foreach (var endpoint in endpoints)
        {
            var server = cacheOptions.ConnectionMultiplexer.GetServer(endpoint);
            if (!server.IsReplica)
            {
                primaries.Add(server);
            }
        }

        if (primaries.Count == 0)
        {
            return 0;
        }

        var usePrefix = !string.IsNullOrEmpty(prefix) || !string.IsNullOrEmpty(_keyPrefix);
        if (usePrefix)
        {
            var pattern = _PrefixPattern(prefix);
            var counts = await Task.WhenAll(
                    primaries.Select(server => _CountKeysByPatternAsync(server, pattern, cancellationToken))
                )
                .ConfigureAwait(false);
            return counts.Sum(count => count.Entries);
        }

        RedisKey[] knownMetadataKeys = [_GetClearMarkerKey(), _CountModeKey.Value, .. _nativeFlushKeys.Value.Write];
        var mode = await _ReadCountModeAsync().ConfigureAwait(false);
        if (mode == _CountFixedMetadata)
        {
            var metadataBefore = await _ReadFixedMetadataAsync(knownMetadataKeys).ConfigureAwait(false);
            var sizes = await Task.WhenAll(primaries.Select(_ReadDatabaseSizeAsync)).ConfigureAwait(false);
            var metadataAfter = await _ReadFixedMetadataAsync(knownMetadataKeys).ConfigureAwait(false);

            // A writer arms scan mode before introducing variable metadata. A flush can also change fixed keys
            // during DBSIZE, so accept the fast count only while both checks agree.
            mode = await _ReadCountModeAsync().ConfigureAwait(false);
            var count = sizes.Sum() - metadataAfter.Count(exists => exists);
            if (mode == _CountFixedMetadata && count >= 0 && metadataBefore.AsSpan().SequenceEqual(metadataAfter))
            {
                return count;
            }
        }

        // An absent indicator leaves old metadata ambiguous, including data surviving an upgrade or a lost
        // indicator. Classify during the exact scan. A concurrent writer can only move this mode to variable.
        var results = await Task.WhenAll(
                primaries.Select(server =>
                    _CountKeysByPatternAsync(server, "*", cancellationToken, mode.IsNull ? knownMetadataKeys : null)
                )
            )
            .ConfigureAwait(false);
        if (mode.IsNull)
        {
            var classified = results.Any(result => result.HasVariableMetadata)
                ? _CountVariableMetadata
                : _CountFixedMetadata;
            try
            {
                await _database
                    .StringSetAsync(
                        _CountModeKey.Value,
                        classified,
                        expiry: classified == _CountFixedMetadata ? _CountFixedMetadataLifetime : null,
                        when: When.NotExists,
                        flags: CommandFlags.DemandMaster
                    )
                    .ConfigureAwait(false);
            }
            catch (RedisException exception)
            {
                // A reader without SET permission can still return the exact scan result.
                _logger.LogUnableToCacheCountMode(exception);
            }
        }

        return results.Sum(result => result.Entries);
    }

    public async ValueTask<TimeSpan?> GetExpirationAsync(string key, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // #11: cache prefixed key to avoid repeated _GetKey allocations (called up to 3x previously)
        var prefixedKey = _GetKey(key);

        Lease<byte>? lease;

        try
        {
            // Lease read (#580): only frame metadata is inspected, so the value bytes stay pooled.
            lease = await _database.StringGetLeaseAsync(prefixedKey, cacheOptions.ReadMode).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (_KeyHoldsSet(exception))
        {
            // The set-add script keeps the server TTL at the expiration of the longest-lived member.
            return await _SetHasLiveMemberAsync(prefixedKey, cancellationToken).ConfigureAwait(false)
                ? await _database.KeyTimeToLiveAsync(prefixedKey, cacheOptions.ReadMode).ConfigureAwait(false)
                : null;
        }

        if (lease is null)
        {
            return null;
        }

        try
        {
            var snapshot = await _ReadSnapshotAsync(prefixedKey, lease.Memory, cacheOptions.ReadMode, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is not { } current)
            {
                return null;
            }

            var frame = current.Frame;
            if (!frame.IsFramed)
            {
                // Raw values carry no logical expiration, so use the server TTL.
                return await _database.KeyTimeToLiveAsync(prefixedKey, cacheOptions.ReadMode).ConfigureAwait(false);
            }

            var now = timeProvider.GetUtcNow().UtcDateTime;

            if (_IsExpired(frame.PhysicalExpiresAt, now))
            {
                return null;
            }

            // Family-2: a tag/clear-invalidated entry has no remaining logical expiration for direct reads.
            var newestMarker = await _ResolveNewestMarkerAsync(frame.Tags).ConfigureAwait(false);

            if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker))
            {
                return null;
            }

            if (frame.SlidingExpiration.HasValue)
            {
                return await _database.KeyTimeToLiveAsync(prefixedKey, cacheOptions.ReadMode).ConfigureAwait(false);
            }

            if (_IsExpired(frame.LogicalExpiresAt, now))
            {
                return null;
            }

            return frame.LogicalExpiresAt?.Subtract(now);
        }
        finally
        {
            lease.Dispose();
        }
    }

    /// <inheritdoc/>
    public async ValueTask<CacheValueWithExpiration<T>> GetWithExpirationAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // Lease read (#580): the value buffer is pool-rented; returned in the finally after deserialization.
        var redisKey = _GetKey(key);
        var lease = await _ReadStringLeaseAsync(redisKey, cacheOptions.ReadMode, cancellationToken)
            .ConfigureAwait(false);

        if (lease is null)
        {
            return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, expiration: null);
        }

        try
        {
            var snapshot = await _ReadSnapshotAsync(redisKey, lease.Memory, cacheOptions.ReadMode, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is not { } current)
            {
                return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, expiration: null);
            }

            var (raw, frame) = current;
            var now = timeProvider.GetUtcNow().UtcDateTime;

            if (frame.IsFramed)
            {
                if (_IsExpired(frame.PhysicalExpiresAt, now))
                {
                    return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, expiration: null);
                }

                // Family-2: a tag/clear-invalidated entry is a miss for direct mirror reads.
                var newestMarker = await _ResolveNewestMarkerAsync(frame.Tags).ConfigureAwait(false);

                if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker))
                {
                    return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, expiration: null);
                }

                if (frame.SlidingExpiration.HasValue)
                {
                    // Sliding: logical expiry is maintained by TTL re-arms; the frame's LogicalExpiresAt is a
                    // lower bound. The re-arm script replies with the key's resulting TTL, so the expiration comes
                    // from that same round trip (previously a follow-up KeyTimeToLiveAsync). Rearm is best-effort:
                    // a null reply means the script did not run or failed (errors logged and swallowed), so the
                    // live-TTL probe remains as the fallback.
                    var rearmTtlMs = await _TryRearmSlidingEntryAsync(redisKey, frame, now, needResultingTtl: true)
                        .ConfigureAwait(false);

                    TimeSpan? ttl;

                    if (rearmTtlMs is > 0)
                    {
                        ttl = TimeSpan.FromMilliseconds(rearmTtlMs.Value);
                    }
                    else if (rearmTtlMs == -2)
                    {
                        // PTTL -2 means the key disappeared between the read and re-arm.
                        return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, expiration: null);
                    }
                    else if (rearmTtlMs == -1)
                    {
                        ttl = null;
                    }
                    else
                    {
                        ttl = await _database.KeyTimeToLiveAsync(redisKey, cacheOptions.ReadMode).ConfigureAwait(false);

                        if (ttl is { Ticks: <= 0 } || (ttl is null && frame.LogicalExpiresAt.HasValue))
                        {
                            return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, expiration: null);
                        }
                    }

                    var slidingValue = frame.IsNull
                        ? CacheValue<T>.Null
                        : new CacheValue<T>(_DeserializeValueSegment<T>(frame.ValueSegment), hasValue: true);

                    return new CacheValueWithExpiration<T>(slidingValue, expiration: ttl);
                }

                if (_IsExpired(frame.LogicalExpiresAt, now))
                {
                    return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, expiration: null);
                }

                var logicalRemaining = frame.LogicalExpiresAt?.Subtract(now);

                var cacheValue = frame.IsNull
                    ? CacheValue<T>.Null
                    : new CacheValue<T>(_DeserializeValueSegment<T>(frame.ValueSegment), hasValue: true);

                return new CacheValueWithExpiration<T>(cacheValue, logicalRemaining);
            }

            // Non-framed (legacy/raw) entry: value is present but carries no logical expiry metadata.
            // Fall back to the live server TTL for the expiration component.
            var legacyValue = _IsNullSentinel(raw.Span)
                ? CacheValue<T>.Null
                : new CacheValue<T>(_DeserializeUnframedValue<T>(raw), hasValue: true);

            var legacyTtl = await _database.KeyTimeToLiveAsync(redisKey, cacheOptions.ReadMode).ConfigureAwait(false);

            if (legacyTtl is { Ticks: <= 0 })
            {
                return new CacheValueWithExpiration<T>(CacheValue<T>.NoValue, expiration: null);
            }

            return new CacheValueWithExpiration<T>(legacyValue, legacyTtl);
        }
        catch (Exception e)
        {
            _logger.LogDeserializationFailed(e, lease.Length, typeof(T).FullName);
            throw;
        }
        finally
        {
            lease.Dispose();
        }
    }

    public ValueTask<CacheValue<ICollection<T>>> GetSetAsync<T>(
        string key,
        int pageIndex = 1,
        int pageSize = 100,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsPositive(pageIndex);
        Argument.IsPositive(pageSize);
        cancellationToken.ThrowIfCancellationRequested();

        return _GetSetMembersAsync<T>(key, skip: (pageIndex - 1L) * pageSize, take: pageSize, cancellationToken);
    }

    public ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync<T>(
        string key,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // A negative take tells the live-members script to return the whole set.
        return _GetSetMembersAsync<T>(key, skip: 0, take: -1, cancellationToken);
    }

    private async ValueTask<CacheValue<ICollection<T>>> _GetSetMembersAsync<T>(
        string key,
        long skip,
        long take,
        CancellationToken cancellationToken
    )
    {
        var set = await _ReadLiveSetMembersAsync(_GetKey(key), skip, take, cancellationToken).ConfigureAwait(false);

        return _RedisValuesToCacheValue<T>(set);
    }

    private async ValueTask<bool> _SetHasLiveMemberAsync(RedisKey redisKey, CancellationToken cancellationToken)
    {
        var members = await _ReadLiveSetMembersAsync(redisKey, skip: 0, take: 1, cancellationToken)
            .ConfigureAwait(false);

        return members.Length > 0;
    }

    private async ValueTask<RedisValue[]> _ReadLiveSetMembersAsync(
        RedisKey redisKey,
        long skip,
        long take,
        CancellationToken cancellationToken
    )
    {
        var generation = await _ReadNativeFlushGenerationAsync(cancellationToken).ConfigureAwait(false);
        var generationKey = _NativeGenerationKey(redisKey, generation);

        try
        {
            // Members expire by Redis's clock (the set-add script scores and prunes them with TIME), so the live-member
            // cutoff is computed there too rather than from the app clock.
            return await SetGetLiveMembersScriptDefinition
                .EvaluateAsync(_database, redisKey, generationKey, skip, take, generation)
                .ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (exception.Kind is RedisErrorKind.WrongType)
        {
            // A value every other read reports as absent is absent here too. A live value keeps failing, and so does a
            // type the cache never writes, because this check cannot read it either.
            if (await _KeyIsLogicallyPresentAsync(redisKey, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }

            return [];
        }
    }

    // Sets are stored as sorted sets, so a string read of their key answers WRONGTYPE. Acting on that answer keeps an
    // ordinary key at one round trip, which asking for the type first would double.
    private static bool _KeyHoldsSet(RedisServerException exception)
    {
        return exception.Kind is RedisErrorKind.WrongType;
    }

    #endregion

    #region Remove

    public async ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var removed = await _DeleteNativeAwareKeysAsync([_GetKey(key)]).ConfigureAwait(false) != 0;

        if (removed)
        {
            CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationRemove, CachingMetrics.TierL2);
            _coordinator.EventsHub.OnRemove(key);
        }

        return removed;
    }

    public async ValueTask<bool> ExpireAsync(string key, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        var redisKey = _GetKey(key);
        RedisValue redisValue;

        try
        {
            // Read from primary: ExpireAsync is a read-modify-write mutation, so a stale replica
            // view can skip expiring a newly written entry or act on an already-deleted one.
            redisValue = await _database.StringGetAsync(redisKey, CommandFlags.DemandMaster).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (_KeyHoldsSet(exception))
        {
            // A set carries no fail-safe reserve, so expiring it removes it, as for the raw values below.
            return await _SetHasLiveMemberAsync(redisKey, cancellationToken).ConfigureAwait(false)
                && await _DeleteNativeAwareKeysAsync([redisKey]).ConfigureAwait(false) != 0;
        }

        if (!redisValue.HasValue)
        {
            return false;
        }

        var frame = RedisCacheEntryFrame.Decode(redisValue);

        // A non-framed (legacy/raw) key carries no logical metadata, so there is no fail-safe reserve to preserve:
        // logical expiration collapses to removal, the same fork the framed no-reserve branch takes below.
        if (!frame.IsFramed)
        {
            if (
                !await _IsNativeValueCurrentAsync(
                        redisKey,
                        (ReadOnlyMemory<byte>)redisValue,
                        CommandFlags.DemandMaster,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            )
            {
                return false;
            }

            return await _DeleteNativeAwareKeysAsync([redisKey]).ConfigureAwait(false) != 0;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;

        if (_IsExpired(frame.PhysicalExpiresAt, now))
        {
            await _database
                .ScriptEvaluateAsync(
                    NativeGenerationScript.DeleteIfUnchanged,
                    [redisKey, _NativeGenerationKey(redisKey)],
                    [redisValue]
                )
                .ConfigureAwait(false);
            return false;
        }

        var (clearAndTagMs, removeMs) = await _ResolveMarkersMsAsync(frame.Tags).ConfigureAwait(false);
        var removeMarker =
            removeMs == _MarkerAbsent ? (DateTime?)null : RedisCacheEntryFrame.FromUnixTimeMilliseconds(removeMs);

        if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, removeMarker))
        {
            await _database
                .ScriptEvaluateAsync(
                    NativeGenerationScript.DeleteIfUnchanged,
                    [redisKey, _NativeGenerationKey(redisKey)],
                    [redisValue]
                )
                .ConfigureAwait(false);
            return false;
        }

        var clearAndTagMarker =
            clearAndTagMs == _MarkerAbsent
                ? (DateTime?)null
                : RedisCacheEntryFrame.FromUnixTimeMilliseconds(clearAndTagMs);

        // An entry already logically expired (by its own LogicalExpiresAt on a non-sliding entry or by a
        // clear/tag marker) is not live: report false and leave its fail-safe reserve and ThrottledUntil untouched.
        var isLogicallyExpired =
            (!frame.SlidingExpiration.HasValue && _IsExpired(frame.LogicalExpiresAt, now))
            || CacheTagInvalidation.IsInvalidated(frame.CreatedAt, clearAndTagMarker);

        if (isLogicallyExpired)
        {
            return false;
        }

        // Physical > Logical is overloaded (fail-safe extension vs sliding's absolute cap); only the former, on a
        // non-sliding entry, is a parachute worth keeping — mirror InMemoryCache.ExpireAsync exactly.
        var hasFailSafeReserve =
            frame.SlidingExpiration is null
            && frame is { LogicalExpiresAt: { } logical, PhysicalExpiresAt: { } physical }
            && physical > logical;

        if (!hasFailSafeReserve)
        {
            return await _DeleteNativeAwareKeysAsync([redisKey]).ConfigureAwait(false) != 0;
        }

        // Re-stamp the logical expiry to now while preserving the physical reserve and the key's server TTL
        // (KeepTtl). Reads now miss; a later failing fail-safe factory can still serve the stale value. The eager
        // stamp is cleared — a logically-expired entry must route the next caller through the factory, not eager
        // refresh. Last-writer-wins under a concurrent fresh write, consistent with the sliding re-arm RMW.
        var reStamped = RedisCacheEntryFrame.Encode(
            frame.ValueSegment.ToArray(),
            frame.IsNull,
            logicalExpiresAt: now,
            physicalExpiresAt: frame.PhysicalExpiresAt,
            slidingExpiration: null,
            eagerRefreshAt: null,
            etag: frame.ETag,
            lastModifiedAt: frame.LastModifiedAt,
            tags: frame.Tags,
            // Logical-expire-in-place is a re-stamp, not a new value: preserve the entry's original birth time.
            // Do not carry ThrottledUntil: already logically-expired or invalidated reserves returned false above,
            // so reaching this branch expires a live entry and must allow the next factory read to run — matching
            // InMemoryCache.
            createdAt: frame.CreatedAt
        );

        // Honor the contract ("true when an entry was found and expired"): When.Exists returns false if the key
        // was evicted between the GET above and this SET (its physical TTL elapsed, or a concurrent RemoveAsync),
        // so surface the actual outcome rather than an unconditional true.
        return await _WriteFrameAsync(redisKey, reStamped, "KEEPTTL", When.Exists, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<bool> RemoveIfEqualAsync<T>(
        string key,
        T? expected,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // The script compares only the value segment; an entry every read reports absent must not match.
        if (!await _KeyIsLogicallyPresentAsync(_GetKey(key), cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var expectedValue = _ToRedisValue(expected);
        var redisKey = (RedisKey)_GetKey(key);
        var redisResult = await scriptsLoader
            .EvaluateAsync(
                _database,
                CacheRemoveIfEqualScriptDefinition.Instance,
                new
                {
                    key = redisKey,
                    generationKey = _NativeGenerationKey(redisKey),
                    expected = expectedValue,
                    expectedIsNull = expected is null ? 1 : 0,
                    headerLen = RedisCacheEntryFrame.HeaderLength,
                    nullValue = _NullValue,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        var removed = (int)redisResult > 0;

        if (removed)
        {
            _coordinator.EventsHub.OnRemove(key);
        }

        return removed;
    }

    public async ValueTask<int> RemoveAllAsync(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(cacheKeys);
        cancellationToken.ThrowIfCancellationRequested();

        var redisKeys = cacheKeys is ICollection<string> collection ? new List<RedisKey>(collection.Count) : [];

        foreach (var key in cacheKeys.Distinct(StringComparer.Ordinal))
        {
            Argument.IsNotNullOrEmpty(key);
            redisKeys.Add(_GetKey(key));
        }

        if (redisKeys.Count is 0)
        {
            return 0;
        }

        long deleted = 0;

        if (IsCluster)
        {
            // #36: group by hash slot ONCE before chunking to avoid re-allocating a Dictionary per chunk.
            // Previously _GroupBySlot was called inside the Chunk loop: N/250 allocations for N keys.
            var slotBuckets = _GroupBySlot(redisKeys, static key => key);
            var batchDeletes = new List<Func<Task<long>>>(slotBuckets.Count);

            // Batches overlap up to the in-flight cap, so the removal costs a few round-trip waves instead of one
            // round trip per batch. On a failing batch the others are still deleted before the exception surfaces.
            foreach (var (slot, bucket) in slotBuckets)
            {
                foreach (var batch in bucket.Chunk(_BatchSize))
                {
                    batchDeletes.Add(() => deleteBatchAsync(slot, batch));
                }
            }

            var batchCounts = await Task.WhenAllBoundedAsync(batchDeletes, _MaxInFlightSlotCommands)
                .ConfigureAwait(false);
            deleted = batchCounts.Sum();

            async Task<long> deleteBatchAsync(int slot, RedisKey[] hashSlotKeys)
            {
                try
                {
                    return await _DeleteNativeAwareKeysAsync(hashSlotKeys).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // Logged per batch because only the first failure reaches the caller.
                    _logger.LogUnableToDeleteHashSlotKeys(e, slot, hashSlotKeys);
                    throw;
                }
            }
        }
        else
        {
            ExceptionDispatchInfo? firstFailure = null;

            foreach (var batch in redisKeys.Chunk(_BatchSize))
            {
                try
                {
                    var count = await _DeleteNativeAwareKeysAsync(batch).ConfigureAwait(false);
                    deleted += count;
                }
                catch (Exception e)
                {
                    _logger.LogUnableToDeleteKeys(e, batch);
                    firstFailure ??= ExceptionDispatchInfo.Capture(e);
                }
            }

            firstFailure?.Throw();
        }

        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationRemove, CachingMetrics.TierL2, deleted);
        _coordinator.EventsHub.OnRemoveAll((int)deleted);

        return (int)deleted;
    }

    public async ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(prefix);
        cancellationToken.ThrowIfCancellationRequested();

        var removed = await _RemoveByPatternAsync(_PrefixPattern(prefix), cancellationToken).ConfigureAwait(false);

        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationRemoveByPrefix, CachingMetrics.TierL2, removed);
        _coordinator.EventsHub.OnRemoveByPrefix(prefix, (int)removed);

        return (int)removed;
    }

    // Scans every primary node for keys matching the pattern and UNLINKs them in batches. Shared by
    // RemoveByPrefixAsync (the instance prefix plus the caller's prefix) and FlushAsync (the instance prefix only).
    private async ValueTask<long> _RemoveByPatternAsync(string pattern, CancellationToken cancellationToken)
    {
        var endpoints = cacheOptions.ConnectionMultiplexer.GetEndPoints();

        if (endpoints.Length is 0)
        {
            return 0;
        }

        var isCluster = IsCluster;
        long deleted = 0;

        // A failed batch or node does not end the sweep: the remaining batches and primaries are still deleted, and the
        // first failure surfaces afterwards, as the per-slot commands of the other bulk operations do. Stopping at the
        // first failure would leave every later node's matching keys behind while the caller only sees one slot fail.
        ExceptionDispatchInfo? firstFailure = null;

        foreach (var endpoint in endpoints)
        {
            var server = cacheOptions.ConnectionMultiplexer.GetServer(endpoint);

            if (server.IsReplica)
            {
                continue;
            }

            var keys = new List<RedisKey>();

            try
            {
                await foreach (
                    var key in server
                        .KeysAsync(pattern: pattern, pageSize: _BatchSize)
                        .WithCancellation(cancellationToken)
                )
                {
                    keys.Add(key);

                    if (keys.Count >= _BatchSize)
                    {
                        deleted += await deleteBatchAsync([.. keys]).ConfigureAwait(false);
                        keys.Clear();
                    }
                }

                if (keys.Count > 0)
                {
                    deleted += await deleteBatchAsync([.. keys]).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The node's scan failed; its unscanned keys stay, the other nodes are still swept.
                firstFailure ??= ExceptionDispatchInfo.Capture(e);
            }
        }

        firstFailure?.Throw();

        return deleted;

        async Task<long> deleteBatchAsync(RedisKey[] batch)
        {
            try
            {
                return await _DeleteKeysAsync(batch, isCluster).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(e);
                return 0;
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(tag);
        cancellationToken.ThrowIfCancellationRequested();

        // O(1) Family-2 logical invalidation: raise-only durable write of the per-tag timestamp marker (one key per
        // tag, so this works on Redis Cluster) plus the local stamp. Reads compare a tagged entry's CreatedAt
        // against it. Routed through WriteTagMarkerAsync so the live path and auto-recovery replay share one
        // raise-only write (on the live path `now` is monotonic, so behavior is unchanged).
        await WriteTagMarkerAsync(tag, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);

        // Member count is not cheaply known (no enumeration by design), so record a single logical remove-by-tag
        // write rather than trying to count affected entries.
        CachingMetrics.RecordWrite(_cacheName, CachingMetrics.OperationRemoveByTag, CachingMetrics.TierL2);
        _coordinator.EventsHub.OnRemoveByTag(tag);
    }

    /// <inheritdoc />
    public async ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // O(1) Family-2 logical clear: raise-only durable write of the single reserved clear-generation marker.
        // Entries born before it read as misses (direct reads) or demote to fail-safe reserves (coordinator);
        // physical reserves survive (unlike FlushAsync). Compared on every read, tagged or not.
        // The event fires only after the marker write succeeds, so a failed clear never reports success to subscribers.
        await _WriteClearMarkerAsync(timeProvider.GetUtcNow(), advanceNativeGeneration: true, cancellationToken)
            .ConfigureAwait(false);

        _coordinator.EventsHub.OnClear();
    }

    /// <inheritdoc />
    public void SeedTagMarker(string tag, DateTimeOffset invalidatedAt)
    {
        Argument.IsNotNullOrEmpty(tag);

        // A backplane peer learned this tag was invalidated at invalidatedAt; stamp our local copy fresh so the
        // next read observes it without waiting for the refresh window (mirrors RemoveByTagAsync's own-read stamp).
        // Raise-only: never lower a marker we already know to be newer.
        var ms = RedisCacheEntryFrame.ToUnixTimeMilliseconds(invalidatedAt.UtcDateTime);
        var ticks = _ClockTicks();

        _RaiseTagMarker(tag, ms, ticks);
    }

    long IDurableTagMarkerReader.TagTimestampResolutionTicks => TimeSpan.TicksPerMillisecond;

    async ValueTask<IReadOnlyDictionary<string, DateTime>> IDurableTagMarkerReader.ReadDurableTagMarkersAsync(
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // A confirmation can retire the L1 marker only when ordinary L2 reads also consult the primary.
        if (tags.Count == 0 || cacheOptions.ReadMode is CommandFlags.PreferReplica or CommandFlags.DemandReplica)
        {
            return ReadOnlyDictionary<string, DateTime>.Empty;
        }

        var keys = new RedisKey[tags.Count];
        for (var i = 0; i < tags.Count; i++)
        {
            keys[i] = _GetTagMarkerKey(tags[i]);
        }

        var values = await _BulkStringGetOrderedAsync(keys, CommandFlags.DemandMaster).ConfigureAwait(false);
        var ticks = _ClockTicks();
        var confirmed = new Dictionary<string, DateTime>(tags.Count, StringComparer.Ordinal);

        for (var i = 0; i < tags.Count; i++)
        {
            var ms = _ParseMarkerMs(values[i]);
            if (ms == _MarkerAbsent)
            {
                continue;
            }

            _RaiseTagMarker(tags[i], ms, ticks);
            confirmed[tags[i]] = RedisCacheEntryFrame.FromUnixTimeMilliseconds(ms);
        }

        _PruneMarkerCacheIfDue();
        return confirmed.AsReadOnly();
    }

    /// <inheritdoc />
    public void SeedClearMarker(DateTimeOffset invalidatedAt)
    {
        var ms = RedisCacheEntryFrame.ToUnixTimeMilliseconds(invalidatedAt.UtcDateTime);

        // Raise-only: a stale push must not lower a newer clear generation this node already observed.
        _clearMarkerMs.InterlockedRaiseTo(ms);
        Interlocked.Exchange(ref _clearMarkerFetchedTicks, _ClockTicks());

        // The push can arrive before the sender's durable write. Sets and counters this node writes from now on belong
        // after the clear, so they need its generation already, or that write would hide them.
        _nativeFlushGeneration.InterlockedRaiseTo(ms);
    }

    /// <inheritdoc />
    public void SeedRemoveMarker(DateTimeOffset invalidatedAt)
    {
        var ms = RedisCacheEntryFrame.ToUnixTimeMilliseconds(invalidatedAt.UtcDateTime);

        // Raise-only: a stale push must not lower a newer remove generation this node already observed.
        _removeMarkerMs.InterlockedRaiseTo(ms);
        Interlocked.Exchange(ref _removeMarkerFetchedTicks, _ClockTicks());
    }

    /// <inheritdoc />
    public async ValueTask WriteTagMarkerAsync(
        string tag,
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(tag);
        cancellationToken.ThrowIfCancellationRequested();

        await _RequireCountScanAsync().ConfigureAwait(false);

        var ms = RedisCacheEntryFrame.ToUnixTimeMilliseconds(invalidatedAt.UtcDateTime);
        await _RaiseDurableMarkerAsync((RedisKey)_GetTagMarkerKey(tag), ms, cancellationToken).ConfigureAwait(false);
        SeedTagMarker(tag, invalidatedAt);
    }

    /// <inheritdoc />
    public ValueTask WriteClearMarkerAsync(
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    ) => _WriteClearMarkerAsync(invalidatedAt, advanceNativeGeneration: false, cancellationToken);

    private async ValueTask _WriteClearMarkerAsync(
        DateTimeOffset invalidatedAt,
        bool advanceNativeGeneration,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_keyPrefix.Length != 0)
        {
            await _RequireCountScanAsync().ConfigureAwait(false);
        }

        var ms = RedisCacheEntryFrame.ToUnixTimeMilliseconds(invalidatedAt.UtcDateTime);
        var stored = _RaiseNativeFlushGeneration(
            await _database.StringGetAsync(_nativeFlushKeys.Value.Read, CommandFlags.DemandMaster).ConfigureAwait(false)
        );
        var isNewClear = await _RaiseDurableMarkerAsync((RedisKey)_GetClearMarkerKey(), ms, cancellationToken)
            .ConfigureAwait(false);

        // The generation can already be at or past this timestamp, after a clear or flush in the same millisecond or on
        // a host whose clock runs ahead. Sets and counters written since then carry it, so a new clear moves past it. A
        // replayed clear finds its marker in place and must keep what was written after it.
        // The hybrid cache seeds a clear here before it writes it, so the generation this node knows can be that seed.
        // Such a clear goes by what Redis stores and by the newest flush, which Redis may not have yet.
        var previous = advanceNativeGeneration
            ? KnownNativeFlushGeneration
            : Math.Max(stored, Interlocked.Read(ref _removeMarkerMs));
        var generation = isNewClear || advanceNativeGeneration ? Math.Max(ms, previous + 1) : ms;

        // The generation lives in another cluster slot, so it takes a second write. Entries are cleared by now, and a
        // caller who cancels must not keep the sets and counters.
        var generationKey = _nativeFlushKeys.Value.Write[1];
        await _RaiseDurableMarkerAsync(generationKey, generation, CancellationToken.None).ConfigureAwait(false);
        _nativeFlushGeneration.InterlockedRaiseTo(generation);
        SeedClearMarker(invalidatedAt);
    }

    /// <inheritdoc />
    public ValueTask WriteRemoveMarkerAsync(
        DateTimeOffset invalidatedAt,
        CancellationToken cancellationToken = default
    ) =>
        _WriteRemoveMarkerAsync(
            invalidatedAt,
            advanceNativeGeneration: false,
            RedisValue.EmptyString,
            sequence: 0,
            cancellationToken
        );

    ValueTask ISequencedCacheFlush.WriteSequencedRemoveMarkerAsync(
        DateTimeOffset invalidatedAt,
        string origin,
        long sequence,
        CancellationToken cancellationToken
    ) => WriteSequencedRemoveMarkerAsync(invalidatedAt, origin, sequence, cancellationToken);

    internal ValueTask WriteSequencedRemoveMarkerAsync(
        DateTimeOffset invalidatedAt,
        string origin,
        long sequence,
        CancellationToken cancellationToken
    ) => _WriteRemoveMarkerAsync(invalidatedAt, advanceNativeGeneration: false, origin, sequence, cancellationToken);

    private async ValueTask _WriteRemoveMarkerAsync(
        DateTimeOffset invalidatedAt,
        bool advanceNativeGeneration,
        RedisValue origin,
        long sequence,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_keyPrefix.Length != 0)
        {
            // Prefixed flush markers add hidden generation/origin keys outside the fixed unprefixed marker set.
            await _RequireCountScanAsync().ConfigureAwait(false);
        }

        var ms = RedisCacheEntryFrame.ToUnixTimeMilliseconds(invalidatedAt.UtcDateTime);
        var generation = await _database
            .ScriptEvaluateAsync(
                NativeGenerationScript.Flush,
                _nativeFlushKeys.Value.Write,
                [ms, advanceNativeGeneration ? 1 : 0, origin, sequence]
            )
            .ConfigureAwait(false);
        _nativeFlushGeneration.InterlockedRaiseTo((long)generation);
        SeedRemoveMarker(invalidatedAt);
    }

    /// <summary>
    /// Raise-only durable marker write (set-if-higher): a recovery replay may carry an older timestamp than a bump
    /// that already landed, so it must never lower the stored marker. Reuses the shared set-if-higher Lua script
    /// (markers carry no expiry, so the optional pexpire is skipped via an empty <c>expires</c> arg).
    /// </summary>
    /// <returns><see langword="true"/> when the stored marker rose.</returns>
    private async ValueTask<bool> _RaiseDurableMarkerAsync(
        RedisKey markerKey,
        long ms,
        CancellationToken cancellationToken
    )
    {
        var result = await scriptsLoader
            .EvaluateAsync(
                _database,
                SetIfHigherScriptDefinition.Instance,
                new
                {
                    key = markerKey,
                    generationKey = markerKey,
                    flushGeneration = RedisValue.EmptyString,
                    value = (RedisValue)ms.ToString(CultureInfo.InvariantCulture),
                    expires = RedisValue.EmptyString,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // The script answers 0 only when the stored value is already as high.
        return (long)result != 0;
    }

    public async ValueTask<long> SetRemoveAsync<T>(
        string key,
        IEnumerable<T> value,
        TimeSpan? expiration,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(value);
        // Zero is allowed (not just positive) so SetAddAsync's expire-immediately branch can delegate here; the
        // expiration is not applied by removal.
        Argument.IsPositiveOrZero(expiration);
        cancellationToken.ThrowIfCancellationRequested();

        var redisValues = new List<RedisValue>();

        if (value is string stringValue)
        {
            redisValues.Add(_ToRedisValue(stringValue));
        }
        else
        {
            redisValues.AddRange(value.Where(v => v is not null).Select(_ToRedisValue));
        }

        if (redisValues.Count is 0)
        {
            return 0;
        }

        var redisKey = _GetKey(key);

        return await _RunSetMutationScriptAsync(
                redisKey,
                redisKey,
                [.. redisValues],
                operation: "remove",
                ttlMilliseconds: -1,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Logical flush (FusionCache Clear(false) parity): a physical wipe of a distributed Redis is unsafe —
        // FLUSHDB only affects the addressed node on a Redis Cluster (and destroys co-tenant data on a shared
        // instance), and an O(N) prefix SCAN+UNLINK does not span shards atomically. Instead bump the reserved
        // remove-generation marker (raise-only durable write): every entry born before it reads as a hard miss with
        // NO fail-safe reserve (distinct from ClearAsync, which preserves reserves). Both markers share one slot;
        // physical memory is reclaimed by each entry's TTL, so GetCountAsync may still count logically-removed
        // entries until they age out. The event fires only after the marker write succeeds.
        await _WriteRemoveMarkerAsync(
                timeProvider.GetUtcNow(),
                advanceNativeGeneration: true,
                RedisValue.EmptyString,
                sequence: 0,
                cancellationToken
            )
            .ConfigureAwait(false);

        _coordinator.EventsHub.OnFlush();
    }

    #endregion

    #region Helpers

    /// <summary>
    /// The SCAN MATCH pattern for every key under <paramref name="prefix" />. The prefix is matched literally: a
    /// tenant id or caller prefix holding <c>* ? [ ] \</c> would otherwise widen the match to other keys.
    /// </summary>
    private string _PrefixPattern(string prefix)
    {
        var literal = _GetKey(prefix);

        if (literal.AsSpan().IndexOfAny(_GlobSpecialCharacters) < 0)
        {
            return literal + "*";
        }

        var builder = new StringBuilder(literal.Length + 8);

        foreach (var c in literal)
        {
            if (_GlobSpecialCharacters.Contains(c))
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.Append('*').ToString();
    }

    private string _GetKey(string key)
    {
        // #555: reject NUL bytes in consumer keys. Redis keys are binary-safe, so the leading-NUL namespace that
        // isolates the Family-2 markers ({KeyPrefix}\0__tag:/\0__clear/\0__remove) is only a real trust boundary if
        // consumer keys are guaranteed NUL-free; without this a crafted key such as "\0__clear" could forge or
        // suppress an invalidation generation. Internal marker keys are built separately and never flow through here.
        Argument.IsFalse(
            key.Contains('\0', StringComparison.Ordinal),
            "Cache keys must not contain NUL ('\\0') bytes."
        );

        return string.IsNullOrEmpty(_keyPrefix) ? key : string.Concat(_keyPrefix, key);
    }

    // #590: one Lua script serves the long and double SetIfHigher/SetIfLower overloads and returns the difference as
    // a string (integer via %d, fractional via tostring). When a key mixes integer and fractional writes, the
    // long-overload difference can be fractional (e.g. "4.5"); parse the exact integer when the reply is integral,
    // otherwise coerce a fractional reply by truncating toward zero (the (long) cast) instead of throwing
    // FormatException. Values past 2^53 already lose precision in the Lua double arithmetic (documented on the
    // script definitions), so the fallback adds no precision loss the pure-long path did not already have.
    private static long _ParseLongReply(RedisResult raw)
    {
        var text = raw.ToString();

        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var exact)
            ? exact
            : (long)double.Parse(text, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Shared body for the six numeric-script operations (Increment×2, SetIfHigher×2, SetIfLower×2).
    /// Each public method handles its own argument validation and zero-expiration early-exit, then delegates
    /// the common script-invocation pattern here.
    /// </summary>
    private async Task<RedisResult> _RunNumericScriptAsync(
        RedisScriptDefinition script,
        string key,
        RedisValue value,
        TimeSpan? expiration,
        CancellationToken cancellationToken,
        bool isFloat = false
    )
    {
        var expiresMs = _GetExpirationMilliseconds(expiration, timeProvider.GetUtcNow());
        var expiresArg = expiresMs ?? RedisValue.EmptyString;

        var redisKey = (RedisKey)_GetKey(key);

        return await _RunNativeMutationAsync(
                redisKey,
                generation =>
                    scriptsLoader.EvaluateAsync(
                        _database,
                        script,
                        new
                        {
                            key = redisKey,
                            generationKey = _NativeGenerationKey(redisKey),
                            flushGeneration = generation,
                            value,
                            expires = expiresArg,
                            isFloat = isFloat ? "1" : "0",
                        },
                        cancellationToken
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a counter or set script with the current flush generation. An entry every read already reports as absent
    /// can keep the key until its server TTL ends, and the script fails on it when it is of another kind, so such an
    /// entry is deleted and the script runs once more.
    /// </summary>
    private async Task<RedisResult> _RunNativeMutationAsync(
        RedisKey redisKey,
        Func<RedisValue, Task<RedisResult>> runScript,
        CancellationToken cancellationToken
    )
    {
        for (var isRetry = false; ; isRetry = true)
        {
            var generation = await _ReadNativeFlushGenerationAsync(cancellationToken, mayWriteNativeMetadata: true)
                .ConfigureAwait(false);

            try
            {
                return await runScript(generation).ConfigureAwait(false);
            }
            catch (RedisServerException) when (!isRetry)
            {
                // The scripts write nothing before they fail on another kind of entry, so a second run counts once.
                // What the key holds decides, not the error: Redis before 7 wraps the one a command in a script raises.
                if (!await _TryDropDeadEntryAsync(redisKey, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }
            }
        }
    }

    private async ValueTask<RedisValue> _ReadNativeFlushGenerationAsync(
        CancellationToken cancellationToken,
        bool mayWriteNativeMetadata = false
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The global marker can be in a different cluster slot. Read it on the primary before running the
        // same-slot data and metadata command so a flush completed on another node cannot be missed.
        var (read, readBeforeMutation, _) = _nativeFlushKeys.Value;
        var markers = await _database
            .StringGetAsync(mayWriteNativeMetadata ? readBeforeMutation : read, CommandFlags.DemandMaster)
            .ConfigureAwait(false);
        _RaiseNativeFlushGeneration(markers);

        var generation = KnownNativeFlushGeneration;
        if (mayWriteNativeMetadata && generation != _MarkerAbsent)
        {
            var countMode = markers.Length > 2 ? markers[2] : (RedisValue?)null;
            await _RequireCountScanAsync(countMode).ConfigureAwait(false);
        }

        return generation == _MarkerAbsent ? RedisValue.EmptyString : generation;
    }

    /// <summary>
    /// Raises what this node knows to the flush marker and generation just read from Redis, and returns that generation.
    /// </summary>
    private long _RaiseNativeFlushGeneration(RedisValue[] markers)
    {
        _removeMarkerMs.InterlockedRaiseTo(_ParseMarkerMs(markers[0]));

        if (!long.TryParse((string?)markers[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var generation))
        {
            generation = _MarkerAbsent;
        }

        _nativeFlushGeneration.InterlockedRaiseTo(generation);

        return generation;
    }

    private long KnownNativeFlushGeneration =>
        Math.Max(Interlocked.Read(ref _nativeFlushGeneration), Interlocked.Read(ref _removeMarkerMs));

    private RedisKey _NativeGenerationKey(RedisKey key, RedisValue generation) =>
        generation.IsNullOrEmpty ? key : _NativeGenerationKey(key);

    private RedisKey _NativeGenerationKey(RedisKey key) =>
        RedisNativeGenerationKey.ForKey(key, cacheOptions.ConnectionMultiplexer.HashSlot(key));

    private string _GetTagMarkerKey(string tag)
    {
        return string.Concat(_keyPrefix, _TagMarkerNamespace, tag);
    }

    private string _GetClearMarkerKey()
    {
        return string.Concat(_keyPrefix, _ClearMarkerSuffix);
    }

    private string _GetRemoveMarkerKey()
    {
        return string.Concat(_keyPrefix, _RemoveMarkerSuffix);
    }

    // Marker freshness is a cache window, so it follows the registered clock like every other expiry here: a test that
    // advances a fake clock ages the cached markers instead of waiting real time.
    private long _ClockTicks()
    {
        return timeProvider.GetTimestamp();
    }

    private bool _MarkerIsFresh(long fetchedTicks)
    {
        if (fetchedTicks == long.MinValue)
        {
            return false;
        }

        var elapsed = timeProvider.GetElapsedTime(fetchedTicks);
        return elapsed < cacheOptions.TagMarkerRefreshWindow;
    }

    /// <summary>
    /// Resolves the newest invalidation marker applicable to an entry — the max of the global clear-generation
    /// marker, the remove-generation marker, and every per-tag marker the entry carries — using the process-local
    /// marker cache and refreshing every stale/missing marker from Redis in ONE bulk read (a single MGET, or one
    /// per hash slot on cluster). Untagged entries resolve only the clear/remove markers. Returns
    /// <see langword="null"/> when no marker applies (entry is never invalidated).
    /// </summary>
    private async ValueTask<DateTime?> _ResolveNewestMarkerAsync(IReadOnlyCollection<string>? tags)
    {
        var (newestMs, removeMs) = await _ResolveMarkersMsAsync(tags).ConfigureAwait(false);

        if (removeMs > newestMs)
        {
            newestMs = removeMs;
        }

        return newestMs == _MarkerAbsent ? null : RedisCacheEntryFrame.FromUnixTimeMilliseconds(newestMs);
    }

    /// <summary>
    /// Resolves the newest clear-generation + per-tag marker and, separately, the remove-generation marker, from the
    /// local marker cache plus one bulk read of every stale marker. They stay apart because the factory-store read
    /// treats them differently: the remove marker is a hard miss, while a clear/tag marker demotes the entry to a
    /// still-servable fail-safe reserve.
    /// </summary>
    private async ValueTask<(long ClearAndTagMs, long RemoveMs)> _ResolveMarkersMsAsync(
        IReadOnlyCollection<string>? tags
    )
    {
        // Direct reads: the remove-generation marker (logical FlushAsync) also makes an entry a miss, alongside
        // the clear- and per-tag markers (all compared on every read, tagged or not). Every marker key is known
        // up front, so all stale ones are fetched in one bulk read below instead of sequential clear GET, tag
        // MGET, then remove GET round trips.
        var clearIsFresh = _MarkerIsFresh(Interlocked.Read(ref _clearMarkerFetchedTicks));
        var removeIsFresh = _MarkerIsFresh(Interlocked.Read(ref _removeMarkerFetchedTicks));
        var newestMs = clearIsFresh ? Interlocked.Read(ref _clearMarkerMs) : _MarkerAbsent;
        var removeMs = removeIsFresh ? Interlocked.Read(ref _removeMarkerMs) : _MarkerAbsent;

        // Collect tags whose cached marker is stale/missing; they join the same bulk read.
        List<string>? stale = null;

        if (tags is { Count: > 0 })
        {
            foreach (var tag in tags)
            {
                if (_markerCache.TryGetValue(tag, out var cached) && _MarkerIsFresh(cached.FetchedTicks))
                {
                    if (cached.MarkerMs > newestMs)
                    {
                        newestMs = cached.MarkerMs;
                    }
                }
                else
                {
                    (stale ??= []).Add(tag);
                }
            }
        }

        if (!clearIsFresh || !removeIsFresh || stale is not null)
        {
            var markerKeys = new RedisKey[(!clearIsFresh ? 1 : 0) + (!removeIsFresh ? 1 : 0) + (stale?.Count ?? 0)];
            var index = 0;

            if (!clearIsFresh)
            {
                markerKeys[index++] = _GetClearMarkerKey();
            }

            if (!removeIsFresh)
            {
                markerKeys[index++] = _GetRemoveMarkerKey();
            }

            if (stale is not null)
            {
                for (var i = 0; i < stale.Count; i++)
                {
                    markerKeys[index++] = _GetTagMarkerKey(stale[i]);
                }
            }

            var values = await _BulkStringGetOrderedAsync(markerKeys).ConfigureAwait(false);
            var fetchedTicks = _ClockTicks();
            index = 0;

            if (!clearIsFresh)
            {
                // Raise-only (mirrors SeedClearMarker): a stale durable read — e.g. a lagging replica — must not
                // lower a newer clear generation a backplane push already seeded. Surface the raised max so this
                // read does not under-invalidate either.
                _clearMarkerMs.InterlockedRaiseTo(_ParseMarkerMs(values[index]));
                Interlocked.Exchange(ref _clearMarkerFetchedTicks, fetchedTicks);

                var clearMs = Interlocked.Read(ref _clearMarkerMs);

                if (clearMs > newestMs)
                {
                    newestMs = clearMs;
                }

                index++;
            }

            if (!removeIsFresh)
            {
                // Raise-only (mirrors SeedRemoveMarker): same stale-replica rationale as the clear marker above.
                _removeMarkerMs.InterlockedRaiseTo(_ParseMarkerMs(values[index]));
                Interlocked.Exchange(ref _removeMarkerFetchedTicks, fetchedTicks);
                removeMs = Interlocked.Read(ref _removeMarkerMs);
                index++;
            }

            if (stale is not null)
            {
                for (var i = 0; i < stale.Count; i++)
                {
                    // Raise-only (mirrors SeedTagMarker): a stale durable read must not lower a newer per-tag
                    // marker a backplane push already seeded. FetchedTicks is still refreshed so the freshness
                    // window holds.
                    var (markerMs, _) = _RaiseTagMarker(stale[i], _ParseMarkerMs(values[index + i]), fetchedTicks);

                    if (markerMs > newestMs)
                    {
                        newestMs = markerMs;
                    }
                }

                // Prune only when a fetch actually happened (mirrors _PrefetchTagMarkersAsync's gating): an
                // all-fresh resolve has nothing new to prune, and fetches recur at least once per refresh
                // window — the same cadence the prune throttle enforces — so gating here skips the per-read
                // throttle check without delaying eviction beyond a window.
                _PruneMarkerCacheIfDue();
            }
        }

        return (newestMs, removeMs);
    }

    private static long _ParseMarkerMs(RedisValue value)
    {
        return RedisCacheEntryFrame.TryParseMarkerMs(value) ?? _MarkerAbsent;
    }

    // Bulk StringGet returning values position-aligned with the input keys, shared by the bulk value reads
    // (GetAllAsync / GetAllWithExpirationAsync / _TryGetAllEntriesAsync) and the tag-marker fetches. Keys carry no
    // hash-tag braces, so distinct keys hash to arbitrary cluster slots — a single flat MGET across them fails
    // with CROSSSLOT on Redis Cluster; split per slot there (manual Dictionary grouping avoids LINQ Lookup
    // allocation + per-group materialization). Non-cluster (and single-key) stays one flat MGET.
    private async Task<RedisValue[]> _BulkStringGetOrderedAsync(RedisKey[] redisKeys, CommandFlags? readMode = null)
    {
        var flags = readMode ?? cacheOptions.ReadMode;
        if (!IsCluster || redisKeys.Length <= 1)
        {
            return await _database.StringGetAsync(redisKeys, flags).ConfigureAwait(false);
        }

        var indexedKeys = new (RedisKey Redis, int Index)[redisKeys.Length];

        for (var i = 0; i < redisKeys.Length; i++)
        {
            indexedKeys[i] = (redisKeys[i], i);
        }

        var values = new RedisValue[redisKeys.Length];
        var slotBuckets = _GroupBySlot(indexedKeys, static entry => entry.Redis);
        var buckets = new List<(RedisKey Redis, int Index)>[slotBuckets.Count];
        var slotReads = new List<Func<Task<RedisValue[]>>>(slotBuckets.Count);

        // Slot MGETs overlap up to the in-flight cap, so a bulk read costs a few round-trip waves instead of one
        // round trip per slot; values are placed by input index once all reads complete.
        foreach (var bucket in slotBuckets.Values)
        {
            var slotKeys = new RedisKey[bucket.Count];

            for (var i = 0; i < bucket.Count; i++)
            {
                slotKeys[i] = bucket[i].Redis;
            }

            buckets[slotReads.Count] = bucket;
            slotReads.Add(() => _database.StringGetAsync(slotKeys, flags));
        }

        var slotValues = await Task.WhenAllBoundedAsync(slotReads, _MaxInFlightSlotCommands).ConfigureAwait(false);

        for (var s = 0; s < buckets.Length; s++)
        {
            var bucket = buckets[s];

            for (var i = 0; i < bucket.Count; i++)
            {
                values[bucket[i].Index] = slotValues[s][i];
            }
        }

        return values;
    }

    /// <summary>
    /// Raises the process-local tag marker for <paramref name="tag"/> to <paramref name="markerMs"/> when it is
    /// newer, always refreshing the freshness stamp to <paramref name="fetchedTicks"/>. Raise-only: a stale durable
    /// read or a backplane push can never lower a newer marker this node already observed; the freshness stamp is
    /// refreshed in both branches so the refresh window holds. Returns the resolved (post-raise) entry. Shared by
    /// <see cref="SeedTagMarker"/>, <see cref="_ResolveMarkersMsAsync"/>, and <see cref="_PrefetchTagMarkersAsync"/>
    /// so the raise-only invariant lives in exactly one place.
    /// </summary>
    private (long MarkerMs, long FetchedTicks) _RaiseTagMarker(string tag, long markerMs, long fetchedTicks)
    {
        return _markerCache.AddOrUpdate(
            tag,
            static (_, state) => (state.markerMs, state.fetchedTicks),
            static (_, existing, state) =>
                existing.MarkerMs >= state.markerMs
                    ? (existing.MarkerMs, state.fetchedTicks)
                    : (state.markerMs, state.fetchedTicks),
            (markerMs, fetchedTicks)
        );
    }

    /// <summary>
    /// Opportunistically bounds <see cref="_markerCache"/> (#547). Throttled to at most once per refresh window and
    /// single-flighted, so the O(cache) scan is amortized off the hot read path. Age-prunes only never-invalidated
    /// (absent) snapshots whose freshness stamp is older than <see cref="_MarkerCacheStaleMultiplier"/> refresh
    /// windows — they are already stale and re-fetched on next use, so their eviction is behavior-preserving.
    /// Raised invalidation markers are exempt from the age-prune: each is this node's raise-only floor (review #5);
    /// the durable marker carries no TTL, and if Redis drops it under an allkeys-* maxmemory policy the floor is
    /// all that keeps entries born before the invalidation from resurrecting. As a fallback for a burst of many
    /// distinct tags the age-prune cannot reclaim, evicts down to <see cref="_MarkerCacheMaxEntries"/> — absent
    /// snapshots first, raised markers only under cap pressure.
    /// </summary>
    private void _PruneMarkerCacheIfDue()
    {
        if (_markerCache.IsEmpty)
        {
            return;
        }

        var refreshWindow = cacheOptions.TagMarkerRefreshWindow;
        var last = Interlocked.Read(ref _lastMarkerCachePruneTicks);

        if (last != long.MinValue && timeProvider.GetElapsedTime(last) < refreshWindow)
        {
            return;
        }

        // Single-flight: one thread scans, concurrent readers skip. A skipped run is retried on the next read.
        if (Interlocked.CompareExchange(ref _markerCachePruneRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Interlocked.Exchange(ref _lastMarkerCachePruneTicks, _ClockTicks());

            var staleThreshold = refreshWindow * _MarkerCacheStaleMultiplier;

            foreach (var (tag, entry) in _markerCache)
            {
                // A raised invalidation marker is never age-evicted: it is the raise-only floor (review #5) that
                // keeps previously-invalidated entries invalidated when the durable no-TTL marker key is lost to
                // an allkeys-* maxmemory eviction. Only the size cap below may surrender it.
                if (entry.MarkerMs != _MarkerAbsent)
                {
                    continue;
                }

                if (
                    entry.FetchedTicks != long.MinValue
                    && timeProvider.GetElapsedTime(entry.FetchedTicks) < staleThreshold
                )
                {
                    continue;
                }

                // Conditional remove: drop only the exact stale snapshot so a concurrent _RaiseTagMarker refresh
                // (which rewrites FetchedTicks) is never clobbered.
                ((ICollection<KeyValuePair<string, (long MarkerMs, long FetchedTicks)>>)_markerCache).Remove(
                    new KeyValuePair<string, (long MarkerMs, long FetchedTicks)>(tag, entry)
                );
            }

            _EvictMarkerCacheToCap();
        }
        finally
        {
            Interlocked.Exchange(ref _markerCachePruneRunning, 0);
        }
    }

    // Fallback size cap for a burst of many distinct tags the age-prune cannot reclaim. Evicts absent
    // (re-derivable) snapshots before raised invalidation markers — a raised marker is the node's raise-only floor
    // and is surrendered only under cap pressure (accepted narrow window) — and within each class the oldest
    // freshness stamp first.
    private void _EvictMarkerCacheToCap()
    {
        var overflow = _markerCache.Count - _MarkerCacheMaxEntries;

        if (overflow <= 0)
        {
            return;
        }

        var snapshot = _markerCache
            .Select(static kvp => (kvp.Key, kvp.Value.MarkerMs, kvp.Value.FetchedTicks))
            .ToArray();

        Array.Sort(snapshot, static (a, b) =>
        {
            var aRaised = a.MarkerMs != _MarkerAbsent;
            var bRaised = b.MarkerMs != _MarkerAbsent;

            return aRaised != bRaised ? (aRaised ? 1 : -1) : a.FetchedTicks.CompareTo(b.FetchedTicks);
        });

        var toRemove = Math.Min(overflow, snapshot.Length);

        for (var i = 0; i < toRemove; i++)
        {
            _markerCache.TryRemove(
                new KeyValuePair<string, (long MarkerMs, long FetchedTicks)>(
                    snapshot[i].Key,
                    (snapshot[i].MarkerMs, snapshot[i].FetchedTicks)
                )
            );
        }
    }

    /// <summary>
    /// Pre-warms <see cref="_markerCache"/> for all unique stale tag markers referenced by the supplied decoded
    /// frames in a single MGET — O(1) Redis round-trip regardless of how many entries share tags.
    /// Called once before the processing loop in <see cref="GetAllWithExpirationAsync{T}"/> so that subsequent
    /// per-entry <see cref="_ResolveNewestMarkerAsync"/> calls hit the local cache without extra network I/O. (#10)
    /// </summary>
    private async ValueTask _PrefetchTagMarkersAsync(RedisCacheEntryFrame.DecodedFrame?[] decodedFrames, DateTime now)
    {
        // Collect all unique stale tags across all non-expired framed entries.
        HashSet<string>? staleTags = null;

        foreach (var frame in decodedFrames)
        {
            if (frame is not { IsFramed: true } f || _IsExpired(f.PhysicalExpiresAt, now) || f.Tags is null)
            {
                continue;
            }

            foreach (var tag in f.Tags)
            {
                if (!_markerCache.TryGetValue(tag, out var cached) || !_MarkerIsFresh(cached.FetchedTicks))
                {
                    (staleTags ??= [with(StringComparer.Ordinal)]).Add(tag);
                }
            }
        }

        if (staleTags is null)
        {
            return;
        }

        // Fetch all stale tag markers in one MGET (one per hash slot on cluster) and populate the local cache.
        var staleList = new List<string>(staleTags);
        var markerKeys = new RedisKey[staleList.Count];

        for (var i = 0; i < staleList.Count; i++)
        {
            markerKeys[i] = _GetTagMarkerKey(staleList[i]);
        }

        var values = await _BulkStringGetOrderedAsync(markerKeys).ConfigureAwait(false);
        var fetchedTicks = _ClockTicks();

        for (var i = 0; i < staleList.Count; i++)
        {
            var ms = _ParseMarkerMs(values[i]);

            // Raise-only (mirrors SeedTagMarker): a stale durable read must not lower a newer per-tag marker a
            // backplane push already seeded. FetchedTicks is still refreshed so the freshness window holds.
            _RaiseTagMarker(staleList[i], ms, fetchedTicks);
        }

        _PruneMarkerCacheIfDue();
    }

    /// <summary>Encodes a value to its bare wire bytes (the value codec) without any envelope framing.</summary>
    /// <remarks>
    /// This output must stay frame-free: the CAS scripts (<see cref="CacheRemoveIfEqualScriptDefinition"/>,
    /// <see cref="CacheReplaceIfEqualScriptDefinition"/>) pass it as the bare <c>expected</c> operand and compare
    /// it against the framed value's sliced value segment. Adding a header here would break that comparison.
    /// </remarks>
    private RedisValue _ToRedisValue<T>(T? value)
    {
        if (value is null)
        {
            return _NullValue;
        }

        if (value is string s)
        {
            return s;
        }

        // byte[] is the cache's native wire format — it IS the serialized form, so store it verbatim and never
        // route it through the ISerializer (a JSON serializer would base64-bloat it, and it would diverge from the
        // IBufferCache raw path). This sits alongside the string fast path; both feed the frame value segment and
        // the CAS `expected` operand from this single choke point, so encode/decode/compare stay consistent.
        if (value is byte[] bytes)
        {
            return bytes;
        }

        return serializer.SerializeToBytes(value);
    }

    private T? _FromRedisValue<T>(RedisValue redisValue, bool treatNullSentinel = true)
    {
        if (!redisValue.HasValue)
        {
            return default;
        }

        if (treatNullSentinel && redisValue == _NullValue)
        {
            return default;
        }

        if (typeof(T) == typeof(string))
        {
            return (T?)(object?)redisValue.ToString();
        }

        // Native byte[]: return the wire bytes verbatim (mirror of the string fast path in _ToRedisValue).
        if (typeof(T) == typeof(byte[]))
        {
            return (T?)(object?)(byte[]?)redisValue;
        }

        // SE.Redis 3.0+ exposes the value as a ReadOnlySequence<byte> over its native storage; deserializing off
        // the sequence skips the byte[] materialization that (byte[])redisValue forces for inline (ShortBlob) values.
        return serializer.Deserialize<T>((ReadOnlySequence<byte>)redisValue!);
    }

    // Byte-level mirror of the _NullValue comparison for the lease/memory read paths (#580). Compares against
    // _NullValueBytes (derived from _NullValue at init) so there is a single sentinel source of truth; RedisValue
    // equality is content-based, so this matches the RedisValue-path comparison exactly.
    private static bool _IsNullSentinel(ReadOnlySpan<byte> value)
    {
        return value.SequenceEqual(_NullValueBytes);
    }

    /// <summary>
    /// Single-key read conversion from a pooled <see cref="Lease{T}"/> (#580). The lease buffer is ArrayPool-owned
    /// and dispose-controlled, so holding the decoded frame's <c>ValueSegment</c> (a slice of the lease) across the
    /// marker-resolve and sliding re-arm awaits is safe; the buffer returns to the pool in the finally after every
    /// consumer (deserializer, sentinel check) has fully materialized its result.
    /// </summary>
    private async ValueTask<CacheValue<T>> _LeaseToCacheValueAsync<T>(
        RedisKey redisKey,
        Lease<byte>? lease,
        bool rearm,
        CancellationToken cancellationToken
    )
    {
        if (lease is null)
        {
            return CacheValue<T>.NoValue;
        }

        try
        {
            var snapshot = await _ReadSnapshotAsync(redisKey, lease.Memory, cacheOptions.ReadMode, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is not { } current)
            {
                return CacheValue<T>.NoValue;
            }

            var (raw, frame) = current;
            if (frame.IsFramed)
            {
                var now = timeProvider.GetUtcNow().UtcDateTime;

                if (
                    _IsExpired(frame.PhysicalExpiresAt, now)
                    || (!frame.SlidingExpiration.HasValue && _IsExpired(frame.LogicalExpiresAt, now))
                )
                {
                    return CacheValue<T>.NoValue;
                }

                // Family-2 logical tag/clear invalidation: a direct read of an invalidated entry is a miss. The
                // physically present reserve is left in place so the coordinator can still serve it stale.
                var newestMarker = await _ResolveNewestMarkerAsync(frame.Tags).ConfigureAwait(false);

                if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker))
                {
                    return CacheValue<T>.NoValue;
                }

                // Bulk reads (GetAllAsync) skip re-arm: re-arming here issues one KeyTimeToLive + KeyExpire per
                // sliding key, turning a single batched StringGet into N sequential round trips. Single-key reads
                // still re-arm so idle-window semantics hold on the hot path.
                if (rearm)
                {
                    await _TryRearmSlidingEntryAsync(redisKey, frame, now).ConfigureAwait(false);
                }

                if (frame.IsNull)
                {
                    return CacheValue<T>.Null;
                }

                var framedValue = _DeserializeValueSegment<T>(frame.ValueSegment);
                return new CacheValue<T>(framedValue, hasValue: true);
            }

            if (_IsNullSentinel(raw.Span))
            {
                return CacheValue<T>.Null;
            }

            var value = _DeserializeUnframedValue<T>(raw);
            return new CacheValue<T>(value, hasValue: true);
        }
        catch (Exception e)
        {
            _logger.LogDeserializationFailed(e, lease.Length, typeof(T).FullName);
            throw;
        }
        finally
        {
            lease.Dispose();
        }
    }

    /// <summary>
    /// Zero-intermediate-copy buffer read. Mirrors <see cref="_LeaseToCacheValueAsync{T}"/> exactly (expiry,
    /// Family-2 tag/clear invalidation, single-key sliding re-arm), but writes the validated payload straight into
    /// <paramref name="destination"/> instead of deserializing it — so the generic path's intermediate
    /// <c>byte[]</c> materialization is skipped and only one copy (frame slice -> caller buffer) is paid.
    /// </summary>
    public async ValueTask<bool> TryGetToAsync(
        string key,
        IBufferWriter<byte> destination,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        Argument.IsNotNull(destination);
        cancellationToken.ThrowIfCancellationRequested();

        // Lease read (#580): the value buffer is pool-rented; the single copy below goes straight from the
        // leased frame slice into the caller's buffer, then the lease returns to the pool in the finally.
        var redisKey = _GetKey(key);
        var lease = await _ReadStringLeaseAsync(redisKey, cacheOptions.ReadMode, cancellationToken)
            .ConfigureAwait(false);

        if (lease is null)
        {
            return false;
        }

        try
        {
            var snapshot = await _ReadSnapshotAsync(redisKey, lease.Memory, cacheOptions.ReadMode, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is not { } current)
            {
                return false;
            }

            var (raw, frame) = current;
            if (frame.IsFramed)
            {
                var now = timeProvider.GetUtcNow().UtcDateTime;

                if (
                    _IsExpired(frame.PhysicalExpiresAt, now)
                    || (!frame.SlidingExpiration.HasValue && _IsExpired(frame.LogicalExpiresAt, now))
                )
                {
                    return false;
                }

                // Family-2 logical tag/clear invalidation: a direct read of an invalidated entry is a miss.
                var newestMarker = await _ResolveNewestMarkerAsync(frame.Tags).ConfigureAwait(false);

                if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker))
                {
                    return false;
                }

                // Single-key reads re-arm the sliding idle window on the hot path.
                await _TryRearmSlidingEntryAsync(redisKey, frame, now).ConfigureAwait(false);

                // Parity with the byte[] fallback: a null-sentinel hit reads as a miss for the buffer path.
                if (frame.IsNull)
                {
                    return false;
                }

                // The single copy: framed value slice -> caller-provided buffer.
                destination.Write(frame.ValueSegment.Span);
                return true;
            }

            // Legacy non-framed entry: the whole stored value is the raw payload.
            if (_IsNullSentinel(raw.Span))
            {
                return false;
            }

            destination.Write(raw.Span);
            return true;
        }
        catch (Exception e)
        {
            _logger.LogDeserializationFailed(e, lease.Length, typeof(byte[]).FullName);
            throw;
        }
        finally
        {
            lease.Dispose();
        }
    }

    /// <summary>
    /// Zero-intermediate-copy buffer write. Mirrors <see cref="_SetEntryCoreAsync{T}"/> + the stamping in
    /// <c>FactoryCacheStoreExtensions.UpsertEntryAsync</c>: validates options, computes the fresh-write stamps once
    /// via <see cref="CacheEntryStamps.Compute"/>, then frames the <see cref="ReadOnlySequence{T}"/> payload
    /// directly into the wire buffer — skipping the generic path's intermediate <c>byte[]</c> materialization.
    /// Behavior (expiry, sliding, CreatedAt stamping, tag invalidation) is identical to the generic upsert.
    /// </summary>
    public async ValueTask UpsertRawAsync(
        string key,
        ReadOnlySequence<byte> value,
        CacheEntryOptions options,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // Validate then stamp, matching UpsertEntryAsync exactly: Compute does the stamp math but does NOT
        // validate, so ValidateOptions (which also validates Tags) runs first at this single choke point.
        CacheEntryStamps.ValidateOptions(options);

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var stamps = CacheEntryStamps.Compute(options, now);
        var redisKey = _GetKey(key);

        var (storedLogicalExpiresAt, storedPhysicalExpiresAt, expiresIn) = _ToStoredExpiration(
            stamps.LogicalExpiresAt,
            stamps.PhysicalExpiresAt,
            options.SlidingExpiration,
            now
        );

        if (expiresIn <= TimeSpan.Zero)
        {
            await _DeleteNativeAwareKeysAsync([redisKey]).ConfigureAwait(false);
            return;
        }

        // Frame the sequence synchronously (Encode consumes it before the StringSet await), so the
        // payload is fully materialized into the wire buffer before any yield — no await precedes Encode.
        var redisValue = RedisCacheEntryFrame.Encode(
            value,
            isNull: false,
            storedLogicalExpiresAt,
            storedPhysicalExpiresAt,
            options.SlidingExpiration,
            stamps.EagerRefreshAt,
            etag: null,
            lastModifiedAt: null,
            options.Tags,
            createdAt: stamps.CreatedAt
        );

        await _WriteFrameAsync(redisKey, redisValue, _FrameTtl(expiresIn), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    private CacheValue<ICollection<T>> _RedisValuesToCacheValue<T>(RedisValue[] redisValues)
    {
        var result = new List<T>();

        foreach (var redisValue in redisValues)
        {
            // SetAddAsync filters null elements out before writing, so any stored member (including a literal
            // string equal to _NullValue) is a real member and must not be treated as a cached null sentinel.
            if (!redisValue.HasValue)
            {
                continue;
            }

            try
            {
                var value = _FromRedisValue<T>(redisValue, treatNullSentinel: false);

                if (value is not null)
                {
                    result.Add(value);
                }
            }
            catch (Exception e)
            {
                _logger.LogDeserializationFailed(e, redisValue.Length(), typeof(T).FullName);
                throw;
            }
        }

        // Empty result -> NoValue (Value:null), matching InMemory. An empty ZRANGEBYSCORE reply is indistinguishable
        // from an absent key here (both yield an empty array) without an extra EXISTS round-trip, so GetSetAsync
        // reports the requested page's members, not key presence: an absent key, an empty set, and a page past the
        // last live member all read as a miss (HasValue == false).
        if (result.Count is 0)
        {
            return CacheValue<ICollection<T>>.NoValue;
        }

        return new CacheValue<ICollection<T>>(result, hasValue: true);
    }

    private async Task<bool> _SetInternalAsync<T>(
        string key,
        T? value,
        TimeSpan? expiresIn = null,
        When when = When.Always
    )
    {
        if (expiresIn is { Ticks: <= 0 })
        {
            await _DeleteNativeAwareKeysAsync([key]).ConfigureAwait(false);
            return false;
        }

        expiresIn = _NormalizeExpiration(expiresIn);
        var now = timeProvider.GetUtcNow();
        var expiresAt = _GetExpirationDateTime(expiresIn, now);

        // #580 zero-concat write: the using scope extends past the SET await because the pooled payload buffer
        // backs the outgoing value until the command is written to the socket.
        using var framed = _EncodeFramedWrite(
            value,
            isNull: value is null,
            logicalExpiresAt: expiresAt,
            physicalExpiresAt: expiresAt,
            slidingExpiration: null,
            // Direct upsert path stamps the birth time so a prior tag/clear marker does not invalidate the new
            // value (Family-2 version-pinning compares CreatedAt against the newest applicable marker).
            createdAt: now.UtcDateTime
        );

        return await _WriteFrameAsync(key, framed.Value, _FrameTtl(expiresIn), when).ConfigureAwait(false);
    }

    private static RedisValue _FrameTtl(TimeSpan? expiration) =>
        expiration is { } ttl ? _ToPositiveMilliseconds(ttl) : RedisValue.EmptyString;

    private async Task<bool> _WriteFrameAsync(
        RedisKey key,
        RedisValue value,
        RedisValue keyTtlMs,
        When when = When.Always,
        RedisValue expectedValue = default,
        bool hasExpectedStamp = false,
        CancellationToken cancellationToken = default
    )
    {
        var condition = when switch
        {
            When.Exists => "XX",
            When.NotExists => "NX",
            _ => "",
        };

        var result = await scriptsLoader
            .EvaluateAsync(
                _database,
                CacheTaggedSetScriptDefinition.Instance,
                new
                {
                    key,
                    generationKey = _NativeGenerationKey(key),
                    value,
                    expectedValue = expectedValue.IsNull ? RedisValue.EmptyString : expectedValue,
                    hasExpectedStamp = hasExpectedStamp ? 1 : 0,
                    keyTtlMs,
                    condition,
                    headerLen = RedisCacheEntryFrame.HeaderLength,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return (int)result == 1;
    }

    private RedisValue _ToFramedRedisValue<T>(T? value, TimeSpan? expiresIn, DateTimeOffset now)
    {
        var expiresAt = _GetExpirationDateTime(expiresIn, now);

        return _EncodeFramedValue(
            value,
            isNull: value is null,
            logicalExpiresAt: expiresAt,
            physicalExpiresAt: expiresAt,
            slidingExpiration: null,
            // Direct upsert path stamps the birth time so a prior tag/clear marker does not invalidate the new
            // value (Family-2 version-pinning compares CreatedAt against the newest applicable marker).
            createdAt: now.UtcDateTime
        );
    }

    // Encodes a framed entry, choosing the lowest-allocation value-segment path. string/byte[] (and the null
    // sentinel) keep their verbatim RedisValue fast path through _ToRedisValue, so encode/decode and the CAS
    // `expected` operand stay byte-consistent. Other types serialize straight into a pooled buffer that Encode
    // copies once into the frame — eliminating the intermediate exact-size byte[] that SerializeToBytes allocates.
    private byte[] _EncodeFramedValue<T>(
        T? value,
        bool isNull,
        DateTime? logicalExpiresAt,
        DateTime? physicalExpiresAt,
        TimeSpan? slidingExpiration,
        DateTime? eagerRefreshAt = null,
        string? etag = null,
        DateTime? lastModifiedAt = null,
        IReadOnlyCollection<string>? tags = null,
        DateTime? createdAt = null,
        DateTime? throttledUntil = null
    )
    {
        // isNull and the string/byte[]/null fast paths both encode through the RedisValue overload, so resolve the
        // segment first and keep the 9-arg Encode tail at a single call site. isNull selects the empty sentinel;
        // otherwise _ToRedisValue preserves the legacy null-sentinel encoding and takes string/byte[] verbatim.
        if (isNull || value is null or string or byte[])
        {
            return RedisCacheEntryFrame.Encode(
                isNull ? RedisValue.EmptyString : _ToRedisValue(value),
                isNull,
                logicalExpiresAt,
                physicalExpiresAt,
                slidingExpiration,
                eagerRefreshAt,
                etag,
                lastModifiedAt,
                tags,
                createdAt,
                throttledUntil
            );
        }

        using var buffer = new PooledByteBufferWriter();
        serializer.Serialize(value, buffer);

        return RedisCacheEntryFrame.Encode(
            new ReadOnlySequence<byte>(buffer.WrittenMemory),
            isNull: false,
            logicalExpiresAt,
            physicalExpiresAt,
            slidingExpiration,
            eagerRefreshAt,
            etag,
            lastModifiedAt,
            tags,
            createdAt,
            throttledUntil
        );
    }

    /// <summary>
    /// Pairs a wire-ready <see cref="RedisValue"/> with the pooled serializer buffer backing its value segment
    /// (#580 zero-concat writes). SE.Redis reads the value when the socket write fires, so the buffer must stay
    /// rented until the write command's await completes: writers scope this in a <see langword="using"/> that extends past
    /// the await. A null owner means the value is a self-contained <c>byte[]</c> with nothing to return.
    /// </summary>
    private readonly struct FramedValueWrite(RedisValue value, PooledByteBufferWriter? payloadOwner) : IDisposable
    {
        public RedisValue Value { get; } = value;

        public void Dispose()
        {
            payloadOwner?.Dispose();
        }
    }

    // #580 zero-concat write: same value-segment fast paths as _EncodeFramedValue, but a serialized payload stays
    // in its pooled buffer and rides the wire as the second ReadOnlySequence segment instead of being concatenated
    // with the header into a fresh byte[] per write. Single-key writers use this; bulk writes (UpsertAllAsync)
    // stay on _EncodeFramedValue because their N pooled buffers would all have to outlive one batched await.
    private FramedValueWrite _EncodeFramedWrite<T>(
        T? value,
        bool isNull,
        DateTime? logicalExpiresAt,
        DateTime? physicalExpiresAt,
        TimeSpan? slidingExpiration,
        DateTime? eagerRefreshAt = null,
        string? etag = null,
        DateTime? lastModifiedAt = null,
        IReadOnlyCollection<string>? tags = null,
        DateTime? createdAt = null,
        DateTime? throttledUntil = null
    )
    {
        if (isNull || value is null or string or byte[])
        {
            var framed = RedisCacheEntryFrame.Encode(
                isNull ? RedisValue.EmptyString : _ToRedisValue(value),
                isNull,
                logicalExpiresAt,
                physicalExpiresAt,
                slidingExpiration,
                eagerRefreshAt,
                etag,
                lastModifiedAt,
                tags,
                createdAt,
                throttledUntil
            );

            return new FramedValueWrite(framed, payloadOwner: null);
        }

        var buffer = new PooledByteBufferWriter();

        try
        {
            serializer.Serialize(value, buffer);

            var spliced = RedisCacheEntryFrame.EncodeSpliced(
                buffer.WrittenMemory,
                logicalExpiresAt,
                physicalExpiresAt,
                slidingExpiration,
                eagerRefreshAt,
                etag,
                lastModifiedAt,
                tags,
                createdAt,
                throttledUntil
            );

            return new FramedValueWrite(spliced, buffer);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

    // Single-tier (L2 only): the per-tier readOptions have no meaning here and are ignored.
    ValueTask<CacheStoreEntry<T>> IFactoryCacheStore.TryGetEntryAsync<T>(
        string key,
        FactoryCacheReadOptions readOptions,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        return _TryGetEntryAsync<T>(key, cancellationToken);
    }

    // Single-tier (L2 only): the per-tier readOptions have no meaning here and are ignored.
    ValueTask<CacheStoreEntry<T>[]> IFactoryCacheStore.TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        FactoryCacheReadOptions readOptions,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(keys);
        cancellationToken.ThrowIfCancellationRequested();

        return _TryGetAllEntriesAsync<T>(keys, cancellationToken);
    }

    // Non-async forwarder: `in` parameters are not allowed on async methods, so copy the descriptor by value.
    ValueTask<bool> IFactoryCacheStore.SetEntryAsync<T>(
        string key,
        in CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken
    )
        where T : default
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        return _SetEntryCoreAsync(key, entry, cancellationToken);
    }

    private async ValueTask<bool> _SetEntryCoreAsync<T>(
        string key,
        CacheStoreEntryWrite<T> entry,
        CancellationToken cancellationToken = default // #7: thread caller token through CAS path
    )
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var (storedLogicalExpiresAt, storedPhysicalExpiresAt, expiresIn) = _ToStoredExpiration(
            entry.LogicalExpiresAt,
            entry.PhysicalExpiresAt,
            entry.SlidingExpiration,
            now
        );
        var redisKey = _GetKey(key);

        if (expiresIn <= TimeSpan.Zero)
        {
            if (entry.ExpectedConcurrencyStamp is null)
            {
                await _DeleteNativeAwareKeysAsync([redisKey]).ConfigureAwait(false);
                return true;
            }

            // CAS delete: the compare and the delete run in one script (the CAS-write script with a zero TTL), so a
            // writer that lands after the caller read the entry keeps its value instead of losing it to a delete that
            // checked an older one.
            if (!_TryDecodeConcurrencyStamp(entry.ExpectedConcurrencyStamp, out var expiredExpectedValue))
            {
                return false;
            }

            return await _WriteFrameAsync(
                    redisKey,
                    RedisValue.EmptyString,
                    0L,
                    expectedValue: expiredExpectedValue,
                    hasExpectedStamp: true,
                    cancellationToken: cancellationToken
                )
                .ConfigureAwait(false);
        }

        // #580 zero-concat write: the using scope extends past the SET/EVALSHA await because the pooled payload
        // buffer backs the outgoing value until the command is written to the socket.
        using var framed = _EncodeFramedWrite(
            entry.Value,
            entry.IsNull,
            storedLogicalExpiresAt,
            storedPhysicalExpiresAt,
            entry.SlidingExpiration,
            entry.EagerRefreshAt,
            entry.ETag,
            entry.LastModifiedAt,
            entry.Tags,
            createdAt: entry.CreatedAt,
            throttledUntil: entry.ThrottledUntil
        );

        var hasExpectedStamp = entry.ExpectedConcurrencyStamp is not null;
        var expectedValue = RedisValue.EmptyString;

        if (hasExpectedStamp && !_TryDecodeConcurrencyStamp(entry.ExpectedConcurrencyStamp!, out expectedValue))
        {
            return false;
        }

        return await _WriteFrameAsync(
                redisKey,
                framed.Value,
                _FrameTtl(expiresIn),
                expectedValue: expectedValue,
                hasExpectedStamp: hasExpectedStamp,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);
    }

    // The concurrency stamp captures the fixed frame header used by CacheTaggedSet to guard writes and deletes.
    // A shorter-than-header value (e.g. a legacy raw value) encodes in full.
    private static string _ToConcurrencyStamp(ReadOnlySpan<byte> value)
    {
        var length = Math.Min(value.Length, RedisCacheEntryFrame.HeaderLength);

        return $"b64:{value[..length].ToBase64()}";
    }

    private static bool _TryDecodeConcurrencyStamp(string stamp, out RedisValue value)
    {
        const string prefix = "b64:";

        if (!stamp.StartsWith(prefix, StringComparison.Ordinal))
        {
            value = RedisValue.Null;
            return false;
        }

        try
        {
            value = Convert.FromBase64String(stamp[prefix.Length..]);
            return true;
        }
        catch (FormatException)
        {
            value = RedisValue.Null;
            return false;
        }
    }

    private static long _ToPositiveMilliseconds(TimeSpan duration)
    {
        var milliseconds = (long)Math.Ceiling(duration.TotalMilliseconds);
        return milliseconds < 1 ? 1 : milliseconds;
    }

    async ValueTask IFactoryCacheStore.TryRearmSlidingAsync(
        string key,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        // No embedded logical lower bound on this path (the coordinator drops it for sliding entries, since it
        // goes stale after a metadata-only re-arm), so the throttle reads the live key TTL.
        await _RearmSlidingTtlAsync(
                _GetKey(key),
                slidingExpiration,
                physicalExpiresAt,
                now,
                embeddedLogicalExpiresAt: null
            )
            .ConfigureAwait(false);
    }

    async ValueTask ISnapshotSlidingCacheStore.TryRearmSlidingIfCurrentAsync(
        string key,
        string concurrencyStamp,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(key);
        cancellationToken.ThrowIfCancellationRequested();

        if (
            !_TryDecodeConcurrencyStamp(concurrencyStamp, out var stamp)
            || (byte[]?)stamp is not { Length: RedisCacheEntryFrame.HeaderLength } header
        )
        {
            return;
        }

        // The sliding window follows the fixed header. Compare it too because writes can share the same
        // millisecond-resolution timestamps and use different windows when their absolute caps coincide.
        var expectedPrefix = new byte[RedisCacheEntryFrame.HeaderLength + sizeof(long)];
        header.CopyTo(expectedPrefix.AsSpan());
        BinaryPrimitives.WriteInt64LittleEndian(
            expectedPrefix.AsSpan(RedisCacheEntryFrame.HeaderLength),
            (long)slidingExpiration.TotalMilliseconds
        );

        await _RearmSlidingTtlAsync(
                _GetKey(key),
                slidingExpiration,
                physicalExpiresAt,
                now,
                embeddedLogicalExpiresAt: null,
                expectedPrefix: expectedPrefix
            )
            .ConfigureAwait(false);
    }

    private async ValueTask<CacheStoreEntry<T>> _TryGetEntryAsync<T>(string key, CancellationToken cancellationToken)
    {
        // Lease read (#580): the value buffer is pool-rented; returned in the finally after the entry is built.
        var redisKey = _GetKey(key);
        var lease = await _ReadStringLeaseAsync(redisKey, cacheOptions.ReadMode, cancellationToken)
            .ConfigureAwait(false);

        if (lease is null)
        {
            return CacheStoreEntry<T>.NotFound;
        }

        try
        {
            var snapshot = await _ReadSnapshotAsync(redisKey, lease.Memory, cacheOptions.ReadMode, cancellationToken)
                .ConfigureAwait(false);
            if (snapshot is not { } current)
            {
                return CacheStoreEntry<T>.NotFound;
            }

            return await _BuildStoreEntryFromDecodedAsync<T>(
                    current.Raw,
                    current.Frame,
                    timeProvider.GetUtcNow().UtcDateTime
                )
                .ConfigureAwait(false);
        }
        finally
        {
            lease.Dispose();
        }
    }

    // #554: bulk framed cold read. Fetches every key in one MGET (one per hash slot on cluster), decodes all
    // frames up-front, then warms the process-local marker cache with a SINGLE per-tag prefetch (plus at most one
    // clear- and one remove-marker read, resolved by the first framed entry below) so the per-entry build resolves
    // clear/remove/tag invalidation entirely from the warm cache — O(1) marker round-trips for the whole batch
    // regardless of how many tagged keys it spans, instead of the O(N) marker MGETs a per-key fan-out incurs.
    // Results are position-aligned with the input keys (a miss is CacheStoreEntry<T>.NotFound); duplicate keys each
    // get their own element and keys are NOT de-duplicated, matching the position-aligned contract.
    private async ValueTask<CacheStoreEntry<T>[]> _TryGetAllEntriesAsync<T>(
        IReadOnlyList<string> keys,
        CancellationToken cancellationToken
    )
    {
        var count = keys.Count;
        var result = new CacheStoreEntry<T>[count];

        if (count == 0)
        {
            return result;
        }

        var redisKeys = new RedisKey[count];

        for (var i = 0; i < count; i++)
        {
            Argument.IsNotNullOrEmpty(keys[i]);
            redisKeys[i] = _GetKey(keys[i]);
        }

        // One round-trip (or one per hash slot on a cluster) to fetch all raw values, gathered into a single
        // index-aligned array — mirrors GetAllAsync/GetAllWithExpirationAsync so the marker prefetch and build loop
        // run once over everything.
        var rawValues = await _BulkStringGetOrderedAsync(redisKeys).ConfigureAwait(false);

        var now = timeProvider.GetUtcNow().UtcDateTime;

        // Decode all frames up-front so the tag-marker prefetch can gather every stale tag across the batch.
        // Bulk reads stay on the materialized-array path (there is no batch lease API); the array is cast out
        // of each RedisValue ONCE here and reused by the per-entry build below.
        var decodedFrames = new RedisCacheEntryFrame.DecodedFrame?[count];
        var rawBytes = new ReadOnlyMemory<byte>[count];
        List<int>? nativeIndexes = null;

        for (var i = 0; i < count; i++)
        {
            if (rawValues[i].HasValue)
            {
                try
                {
                    rawBytes[i] = (byte[])rawValues[i]!;
                    var frame = RedisCacheEntryFrame.DecodeMemory(rawBytes[i]);
                    decodedFrames[i] = frame;

                    if (!frame.IsFramed)
                    {
                        (nativeIndexes ??= []).Add(i);
                    }
                }
                catch (Exception e)
                {
                    _logger.LogDeserializationFailed(e, rawValues[i].Length(), typeof(T).FullName);
                    throw;
                }
            }
        }

        if (nativeIndexes is not null)
        {
            await _RefreshNativeSnapshotsAsync(
                    redisKeys,
                    rawValues,
                    decodedFrames,
                    nativeIndexes,
                    cancellationToken,
                    rawBytes
                )
                .ConfigureAwait(false);
        }

        // Warm _markerCache for every stale tag in ONE MGET (one per hash slot on cluster). The per-entry build
        // loop below runs SEQUENTIALLY, so the first framed entry resolves the clear- and remove-generation markers
        // (one durable read each, then cached in the process-local fields), and every entry's per-tag resolution
        // hits the warm cache — no per-key marker round-trip. This is the O(N)->O(1) marker fix (#554); a concurrent
        // per-key fan-out instead races the cold marker cache and issues one marker MGET per tagged key.
        await _PrefetchTagMarkersAsync(decodedFrames, now).ConfigureAwait(false);

        for (var i = 0; i < count; i++)
        {
            if (!rawValues[i].HasValue)
            {
                result[i] = CacheStoreEntry<T>.NotFound;
                continue;
            }

            result[i] = await _BuildStoreEntryFromDecodedAsync<T>(rawBytes[i], decodedFrames[i]!.Value, now)
                .ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Builds a <see cref="CacheStoreEntry{T}"/> from an already-fetched, already-decoded present value. Shared by
    /// the single-key <see cref="_TryGetEntryAsync{T}"/> (which passes pooled lease memory, #580) and the bulk
    /// <see cref="_TryGetAllEntriesAsync{T}"/> paths so both apply the exact same freshness, remove/clear/tag
    /// invalidation, and metadata-mapping rules. The caller guarantees <paramref name="rawValue"/> holds the
    /// present value's bytes, that <paramref name="frame"/> is its decoded form, and that the backing buffer stays
    /// alive until this method completes. Both callers check the flush generation of raw values before calling.
    /// Framed marker resolution goes through the process-local marker cache, which the bulk caller pre-warms.
    /// </summary>
    private async ValueTask<CacheStoreEntry<T>> _BuildStoreEntryFromDecodedAsync<T>(
        ReadOnlyMemory<byte> rawValue,
        RedisCacheEntryFrame.DecodedFrame frame,
        DateTime now
    )
    {
        var concurrencyStamp = _ToConcurrencyStamp(rawValue.Span);

        if (frame.IsFramed)
        {
            if (_IsExpired(frame.PhysicalExpiresAt, now))
            {
                return CacheStoreEntry<T>.NotFound;
            }

            // For sliding entries the embedded logical timestamp goes stale after a metadata-only re-arm
            // (KeyExpire bumps the key TTL but does not rewrite the frame), so reporting it would make the
            // coordinator treat a live, recently-touched key as logically expired and spuriously re-run the
            // factory. Drop it and let freshness rely on key existence + the physical cap, mirroring the
            // other sliding read paths (_LeaseToCacheValueAsync, _LeaseIsLogicallyPresentAsync).
            var logicalExpiresAt = frame.SlidingExpiration.HasValue ? null : frame.LogicalExpiresAt;
            var slidingExpiration = frame.SlidingExpiration;

            // Every stale marker (remove, clear, tags) comes back from one bulk read, kept apart because they
            // mean different things here.
            var (clearAndTagMs, removeMs) = await _ResolveMarkersMsAsync(frame.Tags).ConfigureAwait(false);
            var removeMarker =
                removeMs == _MarkerAbsent ? (DateTime?)null : RedisCacheEntryFrame.FromUnixTimeMilliseconds(removeMs);

            // Remove-generation (logical FlushAsync): a hard miss with NO fail-safe reserve — distinct from the
            // clear/tag markers below, which demote to a still-servable reserve. Checked first, and before the value
            // is deserialized, so a removed entry never surfaces as a stale candidate the coordinator could serve.
            if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, removeMarker))
            {
                return CacheStoreEntry<T>.NotFound;
            }

            var value = frame.IsNull ? default : _DeserializeValueSegment<T>(frame.ValueSegment);

            // Family-2 logical tag/clear invalidation: demote the entry to logically-expired-but-physically-
            // present so the coordinator re-runs the factory but can still serve this reserve stale on failure.
            // ThrottledUntil is returned as stored: the coordinator decides whether an open fail-safe throttle
            // window holds back the factory, so direct readers of this primitive still see the entry as expired.
            var newestMarker =
                clearAndTagMs == _MarkerAbsent
                    ? (DateTime?)null
                    : RedisCacheEntryFrame.FromUnixTimeMilliseconds(clearAndTagMs);

            if (CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker))
            {
                logicalExpiresAt = logicalExpiresAt < now ? logicalExpiresAt : now;
                slidingExpiration = null;
            }

            return new CacheStoreEntry<T>(
                Found: true,
                IsNull: frame.IsNull,
                Value: value,
                LogicalExpiresAt: logicalExpiresAt,
                PhysicalExpiresAt: frame.PhysicalExpiresAt,
                SlidingExpiration: slidingExpiration
            )
            {
                EagerRefreshAt = frame.EagerRefreshAt,
                ETag = frame.ETag,
                LastModifiedAt = frame.LastModifiedAt,
                CreatedAt = frame.CreatedAt,
                TagTimestampResolutionTicks = TimeSpan.TicksPerMillisecond,
                ThrottledUntil = frame.ThrottledUntil,
                Tags = frame.Tags,
                ConcurrencyStamp = concurrencyStamp,
            };
        }

        if (_IsNullSentinel(rawValue.Span))
        {
            return new CacheStoreEntry<T>(
                Found: true,
                IsNull: true,
                Value: default,
                LogicalExpiresAt: null,
                PhysicalExpiresAt: null,
                SlidingExpiration: null
            )
            {
                ConcurrencyStamp = concurrencyStamp,
            };
        }

        return new CacheStoreEntry<T>(
            Found: true,
            IsNull: false,
            Value: _DeserializeUnframedValue<T>(rawValue),
            LogicalExpiresAt: null,
            PhysicalExpiresAt: null,
            SlidingExpiration: null
        )
        {
            ConcurrencyStamp = concurrencyStamp,
        };
    }

    private async ValueTask<bool> _LeaseIsLogicallyPresentAsync(
        RedisKey redisKey,
        Lease<byte>? lease,
        CommandFlags readMode,
        CancellationToken cancellationToken
    )
    {
        if (lease is null)
        {
            return false;
        }

        try
        {
            return await _IsLogicallyPresentAsync(redisKey, lease.Memory, readMode, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            lease.Dispose();
        }
    }

    private async ValueTask<bool> _IsLogicallyPresentAsync(
        RedisKey redisKey,
        ReadOnlyMemory<byte> raw,
        CommandFlags readMode,
        CancellationToken cancellationToken
    )
    {
        var snapshot = await _ReadSnapshotAsync(redisKey, raw, readMode, cancellationToken).ConfigureAwait(false);
        if (snapshot is not { } current)
        {
            return false;
        }

        var frame = current.Frame;
        if (!frame.IsFramed)
        {
            return true;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;

        if (
            _IsExpired(frame.PhysicalExpiresAt, now)
            || (!frame.SlidingExpiration.HasValue && _IsExpired(frame.LogicalExpiresAt, now))
        )
        {
            return false;
        }

        // Family-2: a tag/clear-invalidated entry is logically absent for direct reads (Exists) and for the
        // conditional writes, even though its physical reserve survives for fail-safe serving.
        var newestMarker = await _ResolveNewestMarkerAsync(frame.Tags).ConfigureAwait(false);
        return !CacheTagInvalidation.IsInvalidated(frame.CreatedAt, newestMarker);
    }

    private async ValueTask<bool> _IsNativeValueCurrentAsync(
        RedisKey redisKey,
        ReadOnlyMemory<byte> expectedValue,
        CommandFlags readMode,
        CancellationToken cancellationToken
    )
    {
        var snapshot = await _ReadNativeSnapshotAsync(redisKey, expectedValue, readMode, cancellationToken)
            .ConfigureAwait(false);
        return snapshot is { } current && current.Raw.Span.SequenceEqual(expectedValue.Span);
    }

    private readonly record struct ReadSnapshot(ReadOnlyMemory<byte> Raw, RedisCacheEntryFrame.DecodedFrame Frame);

    private ValueTask<ReadSnapshot?> _ReadSnapshotAsync(
        RedisKey redisKey,
        ReadOnlyMemory<byte> raw,
        CommandFlags readMode,
        CancellationToken cancellationToken
    )
    {
        var frame = RedisCacheEntryFrame.DecodeMemory(raw);
        return frame.IsFramed
            ? ValueTask.FromResult<ReadSnapshot?>(new ReadSnapshot(raw, frame))
            : _ReadNativeSnapshotAsync(redisKey, raw, readMode, cancellationToken);
    }

    private async ValueTask<ReadSnapshot?> _ReadNativeSnapshotAsync(
        RedisKey redisKey,
        ReadOnlyMemory<byte> initialValue,
        CommandFlags readMode,
        CancellationToken cancellationToken
    )
    {
        var flushGeneration = await _ReadNativeFlushGenerationAsync(cancellationToken).ConfigureAwait(false);

        if (flushGeneration.IsNullOrEmpty)
        {
            return new ReadSnapshot(initialValue, RedisCacheEntryFrame.DecodedFrame.Unframed);
        }

        var snapshot = await _database
            .StringGetAsync([redisKey, _NativeGenerationKey(redisKey)], readMode)
            .ConfigureAwait(false);
        return _DecodeNativeSnapshot(snapshot[0], snapshot[1], (long)flushGeneration);
    }

    private async ValueTask _RefreshNativeSnapshotsAsync(
        IReadOnlyList<RedisKey> redisKeys,
        RedisValue[] rawValues,
        RedisCacheEntryFrame.DecodedFrame?[] decodedFrames,
        List<int> nativeIndexes,
        CancellationToken cancellationToken,
        ReadOnlyMemory<byte>[]? rawBytes = null
    )
    {
        var flushGeneration = await _ReadNativeFlushGenerationAsync(cancellationToken).ConfigureAwait(false);

        if (flushGeneration.IsNullOrEmpty)
        {
            return;
        }

        var snapshotKeys = new RedisKey[2 * nativeIndexes.Count];

        for (var i = 0; i < nativeIndexes.Count; i++)
        {
            var redisKey = redisKeys[nativeIndexes[i]];
            snapshotKeys[2 * i] = redisKey;
            snapshotKeys[(2 * i) + 1] = _NativeGenerationKey(redisKey);
        }

        var snapshots = await _BulkStringGetOrderedAsync(snapshotKeys).ConfigureAwait(false);
        var flushGenerationMs = (long)flushGeneration;

        for (var i = 0; i < nativeIndexes.Count; i++)
        {
            var index = nativeIndexes[i];
            var value = snapshots[2 * i];
            var snapshot = _DecodeNativeSnapshot(value, snapshots[(2 * i) + 1], flushGenerationMs);
            rawValues[index] = snapshot.HasValue ? value : RedisValue.Null;
            decodedFrames[index] = snapshot?.Frame;
            rawBytes?[index] = snapshot?.Raw ?? default;
        }
    }

    // Use the value paired with the generation in the same-slot MGET. An intervening increment can change
    // the bytes without invalidating the key, and a framed replacement carries its own invalidation metadata.
    private static ReadSnapshot? _DecodeNativeSnapshot(RedisValue value, RedisValue generation, long flushGeneration)
    {
        if (value.IsNull)
        {
            return null;
        }

        var raw = (ReadOnlyMemory<byte>)value;
        var frame = RedisCacheEntryFrame.DecodeMemory(raw);
        if (
            !frame.IsFramed
            && (
                !long.TryParse(
                    (string?)generation,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var nativeGeneration
                )
                || nativeGeneration < flushGeneration
            )
        )
        {
            return null;
        }

        return new ReadSnapshot(raw, frame);
    }

    /// <summary>
    /// Whether the key holds an entry every read would serve. A conditional write reads this from the primary first,
    /// because the key can still be physically present after a logical clear, flush, tag removal, or logical expiry.
    /// </summary>
    private async ValueTask<bool> _KeyIsLogicallyPresentAsync(RedisKey redisKey, CancellationToken cancellationToken)
    {
        var lease = await _ReadStringLeaseAsync(redisKey, CommandFlags.DemandMaster, cancellationToken)
            .ConfigureAwait(false);
        return await _LeaseIsLogicallyPresentAsync(redisKey, lease, CommandFlags.DemandMaster, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the string under a key. A set that every set read already reports as absent keeps its key until its server
    /// TTL ends, and a string read of it answers WRONGTYPE, so such a set is deleted and the read is a miss.
    /// </summary>
    private async ValueTask<Lease<byte>?> _ReadStringLeaseAsync(
        RedisKey redisKey,
        CommandFlags readMode,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await _database.StringGetLeaseAsync(redisKey, readMode).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (_KeyHoldsSet(exception))
        {
            if (!await _TryDropDeadSetAsync(redisKey, cancellationToken).ConfigureAwait(false))
            {
                throw;
            }
        }

        // Read the primary now: a replica can still hold the deleted set, and another writer can have stored a value.
        return await _database.StringGetLeaseAsync(redisKey, CommandFlags.DemandMaster).ConfigureAwait(false);
    }

    /// <summary>Deletes the set under a key when every set read already reports it as absent.</summary>
    /// <returns>
    /// <see langword="true"/> when a string can take the key; <see langword="false"/> while the key holds a live set or
    /// a type the cache never writes.
    /// </returns>
    private async ValueTask<bool> _TryDropDeadSetAsync(RedisKey redisKey, CancellationToken cancellationToken)
    {
        var generation = await _ReadNativeFlushGenerationAsync(cancellationToken).ConfigureAwait(false);
        var isFree = await _database
            .ScriptEvaluateAsync(
                NativeGenerationScript.DeleteDeadSet,
                [redisKey, _NativeGenerationKey(redisKey)],
                [generation]
            )
            .ConfigureAwait(false);

        return (bool)isFree;
    }

    /// <summary>
    /// Deletes the set or ordinary value under a key when every read already reports it as absent. A counter in that
    /// state stays for the counter or set script, which drops it when it runs again.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a counter or set can take the key; <see langword="false"/> while the key holds a
    /// live entry or a type the cache never writes.
    /// </returns>
    private async ValueTask<bool> _TryDropDeadEntryAsync(RedisKey redisKey, CancellationToken cancellationToken)
    {
        RedisValue current;

        try
        {
            current = await _database.StringGetAsync(redisKey, CommandFlags.DemandMaster).ConfigureAwait(false);
        }
        catch (RedisServerException exception) when (_KeyHoldsSet(exception))
        {
            return await _TryDropDeadSetAsync(redisKey, cancellationToken).ConfigureAwait(false);
        }

        if (current.IsNull)
        {
            return true;
        }

        var raw = (ReadOnlyMemory<byte>)current;

        if (
            await _IsLogicallyPresentAsync(redisKey, raw, CommandFlags.DemandMaster, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            return false;
        }

        // An ordinary value carries its birth time, so equal bytes are the same dead value. A counter is only its
        // digits, and a live one written since can read the same. Only its generation tells them apart, which the
        // counter and set scripts compare themselves.
        if (RedisCacheEntryFrame.DecodeMemory(raw).IsFramed)
        {
            await _database
                .ScriptEvaluateAsync(
                    NativeGenerationScript.DeleteIfUnchanged,
                    [redisKey, _NativeGenerationKey(redisKey)],
                    [current]
                )
                .ConfigureAwait(false);
        }

        return true;
    }

    private ValueTask<long?> _TryRearmSlidingEntryAsync(
        RedisKey redisKey,
        RedisCacheEntryFrame.DecodedFrame frame,
        DateTime now,
        bool needResultingTtl = false
    )
    {
        if (
            frame.SlidingExpiration is not { } slidingExpiration
            || frame.PhysicalExpiresAt is not { } physicalExpiresAt
        )
        {
            return ValueTask.FromResult<long?>(null);
        }

        // The frame's embedded logical is a lower bound on the live key TTL (a metadata-only re-arm only ever
        // pushes the TTL out, never the frame), so the shared helper can use it to skip the script round trip
        // when even that lower bound is within the re-arm tolerance. A caller consuming the script's TTL reply passes
        // needResultingTtl, which disables that skip: no script run means no TTL to report.
        return _RearmSlidingTtlAsync(
            redisKey,
            slidingExpiration,
            physicalExpiresAt,
            now,
            needResultingTtl ? null : frame.LogicalExpiresAt
        );
    }

    /// <summary>
    /// Conditionally re-arms a sliding entry's TTL via the SlidingRearm script. Returns the script's reply —
    /// the key's resulting TTL in milliseconds (new TTL after a re-arm, live PTTL when skipped, -1 persistent,
    /// -2 missing) — or <see langword="null"/> when the script did not run (physical cap reached, fast-path
    /// skip) or failed (best-effort: errors are logged and swallowed).
    /// </summary>
    private async ValueTask<long?> _RearmSlidingTtlAsync(
        RedisKey redisKey,
        TimeSpan slidingExpiration,
        DateTime physicalExpiresAt,
        DateTime now,
        DateTime? embeddedLogicalExpiresAt,
        RedisValue expectedPrefix = default
    )
    {
        var remainingToCap = physicalExpiresAt - now;

        if (remainingToCap <= TimeSpan.Zero)
        {
            return null;
        }

        var expiresIn = _Min(slidingExpiration, remainingToCap);

        // Fast path: the embedded logical is a lower bound on the live deadline, so when even it is within the
        // tolerance of the re-armed deadline, the live TTL is too: skip both the re-arm and its round trip.
        if (
            embeddedLogicalExpiresAt is { } embeddedLogical
            && !CacheEntryStamps.ShouldRearmSliding(embeddedLogical, now.Add(expiresIn), slidingExpiration)
        )
        {
            return null;
        }

        try
        {
            // #9: single-RTT atomic TTL-check-and-conditional-PEXPIRE via the loaded SlidingRearm script (EVALSHA
            // with NOSCRIPT recovery). Previously issued KeyTimeToLiveAsync then (conditionally) KeyExpireAsync.
            // The script replies with the key's resulting TTL, so GetWithExpirationAsync reads the expiration
            // from this same round trip instead of a follow-up KeyTimeToLiveAsync probe.
            var rearmToleranceMs = (long)CacheEntryStamps.GetSlidingRearmTolerance(slidingExpiration).TotalMilliseconds;
            var newTtlMs = (long)expiresIn.TotalMilliseconds;

            var result = await scriptsLoader
                .EvaluateAsync(
                    _database,
                    SlidingRearmScriptDefinition.Instance,
                    new
                    {
                        key = redisKey,
                        rearmToleranceMs = (RedisValue)rearmToleranceMs,
                        newTtlMs = (RedisValue)newTtlMs,
                        expectedPrefix = expectedPrefix.IsNull ? RedisValue.EmptyString : expectedPrefix,
                    }
                )
                .ConfigureAwait(false);

            return (long)result;
        }
        catch (Exception exception)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogSlidingExpirationRearmFailed(exception, redisKey.ToString());
            }

            return null;
        }
    }

    private static bool _IsExpired(DateTime? expiresAt, DateTime now)
    {
        return expiresAt <= now;
    }

    private static TimeSpan _Min(TimeSpan left, TimeSpan right)
    {
        return left <= right ? left : right;
    }

    private T? _DeserializeUnframedValue<T>(ReadOnlyMemory<byte> raw)
    {
        // Atomic counters (IncrementAsync, SetIfHigherAsync, SetIfLowerAsync) are stored as plain invariant-culture
        // ASCII numeric strings so Redis's native INCRBY/INCRBYFLOAT commands can mutate them. Parse those directly
        // rather than routing them through ISerializer, which for binary codecs like MessagePack would misinterpret
        // ASCII digits (e.g. '5' = 0x35 = fixint 53). Non-numeric legacy payloads fall back to the value serializer.
        if (_TryParseNativeCounter<T>(raw.Span, out var counterValue))
        {
            return counterValue;
        }

        return _DeserializeValueSegment<T>(raw);
    }

    private static bool _TryParseNativeCounter<T>(ReadOnlySpan<byte> utf8, out T? value)
    {
        if (utf8.IsEmpty)
        {
            value = default;
            return false;
        }

        var targetType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        const NumberStyles signedIntStyles = NumberStyles.AllowLeadingSign;
        const NumberStyles floatStyles =
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;

        if (targetType == typeof(long))
        {
            if (long.TryParse(utf8, signedIntStyles, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(int))
        {
            if (int.TryParse(utf8, signedIntStyles, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(double))
        {
            if (
                double.TryParse(utf8, floatStyles, CultureInfo.InvariantCulture, out var parsed)
                && double.IsFinite(parsed)
            )
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(decimal))
        {
            if (decimal.TryParse(utf8, floatStyles, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(float))
        {
            if (
                float.TryParse(utf8, floatStyles, CultureInfo.InvariantCulture, out var parsed)
                && float.IsFinite(parsed)
            )
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(short))
        {
            if (short.TryParse(utf8, signedIntStyles, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(sbyte))
        {
            if (sbyte.TryParse(utf8, signedIntStyles, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(ulong))
        {
            if (ulong.TryParse(utf8, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(uint))
        {
            if (uint.TryParse(utf8, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(ushort))
        {
            if (ushort.TryParse(utf8, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }
        else if (targetType == typeof(byte))
        {
            if (byte.TryParse(utf8, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
            {
                value = (T)(object)parsed;
                return true;
            }
        }

        value = default;
        return false;
    }

    private T? _DeserializeValueSegment<T>(ReadOnlyMemory<byte> segment)
    {
        // Deserialize the framed value segment off the raw bytes; an empty non-null segment yields the
        // empty value (e.g. "") rather than default, since the frame already proved the value is present.
        if (typeof(T) == typeof(string))
        {
            return (T?)(object)Encoding.UTF8.GetString(segment.Span);
        }

        // Native byte[]: the framed value segment IS the payload — copy it out verbatim, no serializer. (The
        // IBufferCache.TryGetToAsync path avoids even this copy by writing the segment straight to the caller.)
        if (typeof(T) == typeof(byte[]))
        {
            return (T?)(object)segment.ToArray();
        }

        // The buffer-first serializer reads the framed value segment in place — no MemoryStream wrapper and no
        // intermediate byte[] copy. (RedisValue is decoded into a managed array by StackExchange.Redis, so the
        // ReadOnlyMemory<byte> here is already contiguous.)
        return serializer.Deserialize<T>(segment);
    }

    private async Task<int> _SetAllInternalAsync(KeyValuePair<RedisKey, RedisValue>[] pairs, TimeSpan? expiresIn)
    {
        var keys = new RedisKey[pairs.Length * 2];
        var args = new RedisValue[pairs.Length + 2];
        args[0] = _FrameTtl(expiresIn);
        args[1] = expiresIn.HasValue && _supportsMsetExLazy.Value ? 1 : 0;

        for (var i = 0; i < pairs.Length; i++)
        {
            var (key, value) = pairs[i];
            keys[i] = key;
            keys[pairs.Length + i] = _NativeGenerationKey(key);
            args[i + 2] = value;
        }

        return (int)
            await _database.ScriptEvaluateAsync(NativeGenerationScript.SetFrames, keys, args).ConfigureAwait(false);
    }

    // #37: extracted into a static factory so _supportsMsetExLazy captures no instance state.
    // Lazy<bool> gives us thread-safe once-only initialization matching the _isClusterLazy pattern.
    private static bool _DetectMsetexSupport(IConnectionMultiplexer connectionMultiplexer)
    {
        // Redis 8.4 RC1 is internally versioned as 8.3.224
        var minVersion = new Version(8, 3, 224);
        var endpoints = connectionMultiplexer.GetEndPoints();

        if (endpoints.Length is 0)
        {
            return false;
        }

        var foundConnectedPrimary = false;

        foreach (var endpoint in endpoints)
        {
            var server = connectionMultiplexer.GetServer(endpoint);

            if (server is { IsConnected: true, IsReplica: false })
            {
                foundConnectedPrimary = true;

                if (server.Version < minVersion)
                {
                    return false;
                }
            }
        }

        return foundConnectedPrimary;
    }

    /// <summary>
    /// The frame stamps and key TTL for a write that carries absolute expiration stamps. A
    /// <see cref="DateTime.MaxValue"/> stamp means the entry never expires (the <see cref="CacheStoreEntryWrite{T}"/>
    /// contract, and what <see cref="CacheEntryStamps.Compute"/> produces for a <see cref="TimeSpan.MaxValue"/>
    /// duration), so it is stored the way <c>UpsertAsync(key, value, expiration: null)</c> stores one: no stamp in the
    /// frame and no key TTL. Without this the key would get a TTL thousands of years long and
    /// <see cref="GetExpirationAsync"/> would report that span instead of <see langword="null"/>. A sliding entry keeps
    /// its physical stamp, because the sliding re-arm caps each new window at it.
    /// </summary>
    private static (DateTime? LogicalExpiresAt, DateTime? PhysicalExpiresAt, TimeSpan? ExpiresIn) _ToStoredExpiration(
        DateTime logicalExpiresAt,
        DateTime physicalExpiresAt,
        TimeSpan? slidingExpiration,
        DateTime now
    )
    {
        var keyExpiresAt = slidingExpiration is null ? physicalExpiresAt : logicalExpiresAt;

        return (
            logicalExpiresAt == DateTime.MaxValue ? null : logicalExpiresAt,
            slidingExpiration is null && physicalExpiresAt == DateTime.MaxValue ? null : physicalExpiresAt,
            keyExpiresAt == DateTime.MaxValue ? null : keyExpiresAt - now
        );
    }

    private TimeSpan? _NormalizeExpiration(TimeSpan? expiresIn)
    {
        if (!expiresIn.HasValue || expiresIn.Value == TimeSpan.MaxValue)
        {
            return null;
        }

        var expiresAt = timeProvider.GetUtcNow().UtcDateTime.SafeAdd(expiresIn.Value);
        return expiresAt == DateTime.MaxValue ? null : expiresIn;
    }

    private static long? _GetExpirationMilliseconds(TimeSpan? expiresIn, DateTimeOffset now)
    {
        if (!expiresIn.HasValue || expiresIn.Value == TimeSpan.MaxValue)
        {
            return null;
        }

        var expiresAt = now.UtcDateTime.SafeAdd(expiresIn.Value);

        if (expiresAt == DateTime.MaxValue)
        {
            return null;
        }

        // Round up: truncating a positive expiration under 1 ms to 0 makes the scripts' PEXPIRE 0 delete the key the
        // operation just wrote, and the caller then sees an error for a write that applied.
        return _ToPositiveMilliseconds(expiresIn.Value);
    }

    private static DateTime? _GetExpirationDateTime(TimeSpan? expiresIn, DateTimeOffset now)
    {
        if (!expiresIn.HasValue || expiresIn.Value == TimeSpan.MaxValue)
        {
            return null;
        }

        var expiresAt = now.UtcDateTime.SafeAdd(expiresIn.Value);
        return expiresAt == DateTime.MaxValue ? null : expiresAt;
    }

    private async ValueTask<long> _RunSetMutationScriptAsync(
        RedisKey key,
        string logKey,
        RedisValue[] values,
        string operation,
        long ttlMilliseconds,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var result = await _RunNativeMutationAsync(
                key,
                generation =>
                    SetAddWithExpireScriptDefinition.EvaluateAsync(
                        _database,
                        key,
                        _NativeGenerationKey(key),
                        _GetSetMutationScriptValues(operation, ttlMilliseconds, generation, values)
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        var valuesResult = (RedisResult[]?)result;

        if (valuesResult is null || valuesResult.Length < 2)
        {
#pragma warning disable CS0618 // The replacement constructor needs the experimental RedisErrorKind; keep this one until it exits preview.
            throw new RedisServerException("Unexpected set mutation script result.");
#pragma warning restore CS0618
        }

        var changed = (long)valuesResult[0];
        var pruned = (long)valuesResult[1];

        if (pruned > 0)
        {
            _logger.LogExpiredValuesRemoved(pruned, logKey);
        }

        return changed;
    }

    private static RedisValue[] _GetSetMutationScriptValues(
        string operation,
        long ttlMilliseconds,
        RedisValue generation,
        RedisValue[] values
    )
    {
        var scriptValues = new RedisValue[values.Length + 4];
        scriptValues[0] = operation;
        scriptValues[1] = ttlMilliseconds;
        scriptValues[2] = RedisCacheEntryFrame.MaxUnixEpochMilliseconds;
        scriptValues[3] = generation;
        values.CopyTo(scriptValues, 4);

        return scriptValues;
    }

    private async Task<long> _DeleteKeysAsync(RedisKey[] keys, bool isCluster)
    {
        if (isCluster)
        {
            var slotBuckets = _GroupBySlot(keys, static key => key);
            var slotDeletes = new List<Func<Task<long>>>(slotBuckets.Count);

            // Slot DELs overlap up to the in-flight cap, so a scan page costs a few round-trip waves instead of one
            // round trip per slot. On a failing slot the others are still deleted before the exception surfaces.
            foreach (var bucket in slotBuckets.Values)
            {
                slotDeletes.Add(() => _DeleteNativeAwareKeysAsync([.. bucket]));
            }

            var slotCounts = await Task.WhenAllBoundedAsync(slotDeletes, _MaxInFlightSlotCommands)
                .ConfigureAwait(false);

            return slotCounts.Sum();
        }

        return await _DeleteNativeAwareKeysAsync(keys).ConfigureAwait(false);
    }

    private async Task<long> _DeleteNativeAwareKeysAsync(RedisKey[] keys)
    {
        var dataAndGenerations = new RedisKey[keys.Length * 2];
        keys.CopyTo(dataAndGenerations, 0);
        for (var i = 0; i < keys.Length; i++)
        {
            dataAndGenerations[keys.Length + i] = _NativeGenerationKey(keys[i]);
        }

        return (long)
            await _database
                .ScriptEvaluateAsync(NativeGenerationScript.Delete, dataAndGenerations)
                .ConfigureAwait(false);
    }

    // Groups items into per-Redis-cluster-hash-slot buckets, preserving input order within each bucket. Used by
    // the cluster paths of the batch operations to split a multi-key command into one command per slot (a single
    // MGET/MSET/DEL/UNLINK cannot span slots on Redis Cluster). Manual Dictionary grouping is used over LINQ
    // GroupBy/ToLookup to avoid the Lookup allocation and per-group materialization on these hot paths.
    private Dictionary<int, List<T>> _GroupBySlot<T>(IReadOnlyList<T> items, Func<T, RedisKey> keySelector)
    {
        var slotBuckets = new Dictionary<int, List<T>>();

        foreach (var item in items)
        {
            var slot = cacheOptions.ConnectionMultiplexer.HashSlot(keySelector(item));

            if (!slotBuckets.TryGetValue(slot, out var bucket))
            {
                bucket = [];
                slotBuckets[slot] = bucket;
            }

            bucket.Add(item);
        }

        return slotBuckets;
    }

    private async Task<long> _ReadDatabaseSizeAsync(IServer server)
    {
        try
        {
            return await server.DatabaseSizeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogUnableToReadDatabaseSize(e, server.EndPoint);
            throw;
        }
    }

    private Task<RedisValue> _ReadCountModeAsync() =>
        _database.StringGetAsync(_CountModeKey.Value, CommandFlags.DemandMaster);

    private Task<bool[]> _ReadFixedMetadataAsync(RedisKey[] keys) =>
        Task.WhenAll(keys.Select(key => _database.KeyExistsAsync(key, CommandFlags.DemandMaster)));

    private async ValueTask _RequireCountScanAsync(RedisValue? observedMode = null)
    {
        var mode = observedMode ?? await _ReadCountModeAsync().ConfigureAwait(false);
        if (mode != _CountVariableMetadata)
        {
            await _database
                .StringSetAsync(_CountModeKey.Value, _CountVariableMetadata, flags: CommandFlags.DemandMaster)
                .ConfigureAwait(false);
        }
    }

    private static async Task<(long Entries, bool HasVariableMetadata)> _CountKeysByPatternAsync(
        IServer server,
        string pattern,
        CancellationToken cancellationToken,
        RedisKey[]? knownMetadataKeys = null
    )
    {
        const int pageSize = 2500;
        long count = 0;
        var hasVariableMetadata = false;

        await foreach (
            var key in server.KeysAsync(pattern: pattern, pageSize: pageSize).WithCancellation(cancellationToken)
        )
        {
            // A database-wide scan can see markers written by any cache prefix. Cache data keys are NUL-free.
            var name = (string)key!;

            if (name.Contains('\0', StringComparison.Ordinal))
            {
                hasVariableMetadata |= knownMetadataKeys?.Contains(key) == false;
                continue;
            }

            count++;
        }

        return (count, hasVariableMetadata);
    }

    #endregion

    /// <inheritdoc />
    public void Dispose()
    {
        _coordinator.Dispose();
    }
}

internal static partial class RedisCacheLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "UnableToReadDatabaseSize",
        Level = LogLevel.Error,
        Message = "Unable to read database size from {Endpoint}"
    )]
    internal static partial void LogUnableToReadDatabaseSize(
        this ILogger logger,
        Exception exception,
        System.Net.EndPoint? endpoint
    );

    [LoggerMessage(
        EventId = 2,
        EventName = "UnableToDeleteHashSlotKeys",
        Level = LogLevel.Error,
        Message = "Unable to delete {HashSlot} keys ({Keys})"
    )]
    internal static partial void LogUnableToDeleteHashSlotKeys(
        this ILogger logger,
        Exception exception,
        int hashSlot,
        RedisKey[] keys
    );

    [LoggerMessage(
        EventId = 3,
        EventName = "UnableToDeleteKeys",
        Level = LogLevel.Error,
        Message = "Unable to delete keys ({Keys})"
    )]
    internal static partial void LogUnableToDeleteKeys(this ILogger logger, Exception exception, RedisKey[] keys);

    [LoggerMessage(
        EventId = 4,
        EventName = "DeserializationFailed",
        Level = LogLevel.Error,
        Message = "Unable to deserialize cached value of {ValueLength} bytes to type {Type}"
    )]
    internal static partial void LogDeserializationFailed(
        this ILogger logger,
        Exception exception,
        long valueLength,
        string? type
    );

    [LoggerMessage(
        EventId = 5,
        EventName = "ExpiredValuesRemoved",
        Level = LogLevel.Trace,
        Message = "Removed {ExpiredValues} expired values for key: {Key}"
    )]
    internal static partial void LogExpiredValuesRemoved(this ILogger logger, long expiredValues, string key);

    [LoggerMessage(
        EventId = 6,
        EventName = "SlidingExpirationRearmFailed",
        Level = LogLevel.Debug,
        Message = "Unable to re-arm sliding expiration for cache key {Key}; the value will still be returned."
    )]
    internal static partial void LogSlidingExpirationRearmFailed(this ILogger logger, Exception exception, string key);

    [LoggerMessage(
        EventId = 7,
        EventName = "SlidingExpirationRefreshFailed",
        Level = LogLevel.Warning,
        Message = "Unable to refresh sliding expiration for cache key {Key}."
    )]
    internal static partial void LogSlidingExpirationRefreshFailed(
        this ILogger logger,
        Exception exception,
        string key
    );

    [LoggerMessage(
        EventId = 8,
        EventName = "UnableToCacheCountMode",
        Level = LogLevel.Debug,
        Message = "Unable to record the Redis count mode. Future unprefixed counts may scan again."
    )]
    internal static partial void LogUnableToCacheCountMode(this ILogger logger, Exception exception);
}
