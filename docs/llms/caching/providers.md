---
domain: Caching
packages: Caching.InMemory, Caching.Redis
---

# InMemory and Redis providers

> Part of [Caching](../caching.md). Setup, options, and provider-specific behavior of `Headless.Caching.InMemory` and `Headless.Caching.Redis`, including the Redis backplane for hybrid caches.

## Headless.Caching.InMemory

In-process cache for single-instance applications, tests, and the L1 of a hybrid cache.

### Setup

```bash
dotnet add package Headless.Caching.InMemory
```

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHeadlessCaching(setup => setup.UseInMemory());
```

Pick one shape: `AddHeadlessCaching` may run only once per service collection. With options:

```csharp
builder.Services.AddHeadlessCaching(setup =>
    setup.UseInMemory(options =>
    {
        options.MaxItems = 10000;
        options.CloneValues = true;
        options.DefaultEntryOptions = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) };
    })
);
```

As the memory tier of a default hybrid instead of the default `ICache` (see [Hybrid cache](hybrid.md#headlesscachinghybrid)):

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.AddMemoryTier();
    setup.AddRedisTier(options => options.ConnectionMultiplexer = redis); // redis: ConnectionMultiplexer.Connect(...)
    setup.UseHybrid();
    setup.UseRedisBackplane();
});
```

Named instances, each with its own options; the setup still needs exactly one default `Use*`:

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.UseInMemory();
    setup.AddNamed("orders", i => i.UseInMemory(options => options.MaxItems = 1000));
});

public sealed class OrderService(ICacheProvider cacheProvider)
{
    private readonly ICache _cache = cacheProvider.GetCache("orders");
}
```

**Verify:** no startup signal and no health check; an in-process cache has nothing to reach. In a test, resolve `ICache` from the built provider and assert that `UpsertAsync` followed by `GetAsync` returns `HasValue = true`.

### Configuration

Canonical section `Headless:Caching:InMemory` (`InMemoryCacheOptions.SectionPath`; named instances bind `Headless:Caching:InMemory:{name}` via parameterless `UseInMemory()`). Ships a generated `ConfigurationSchema.json` for IDE completion.

| Option | Default | Description |
| --- | --- | --- |
| `KeyPrefix` | `""` | Prefix for all cache keys. Must not contain NUL (`\0`) characters. |
| `DefaultEntryOptions` | `null` | Default `CacheEntryOptions` for the option-less `GetOrAddAsync` overloads; `null` makes them throw. When set, its `Duration` must be greater than zero, or the host fails to start. |
| `MaxItems` | 10000 | Most items before `CapacityPolicy` applies. `null` removes the cap. |
| `CapacityPolicy` | `EvictLru` | What a write does at `MaxItems` or `MaxMemorySize`. `EvictLru` evicts live entries. `RejectNewEntries` refuses the write; see [Refuse writes at capacity](#refuse-writes-at-capacity). |
| `CloneValues` | `false` | Clone values on read and write, so callers cannot mutate a cached instance. Without it the cache stores and returns object references. |
| `MaxMemorySize` | `null` | Most total bytes. Requires `SizeCalculator`. |
| `SizeCalculator` | `null` | Computes an entry's size in bytes. Required for `MaxMemorySize` and `MaxEntrySize`. |
| `MaxEntrySize` | `null` | Most bytes for one entry across value, numeric, and set writes. Requires `SizeCalculator`. |
| `ShouldThrowOnMaxEntrySizeExceeded` | `false` | Throw for an entry over `MaxEntrySize` instead of logging and skipping it. |
| `ShouldThrowOnSerializationError` | `true` | Throw when cloning fails. |
| `MaintenanceInterval` | 250 ms | Interval between background maintenance sweeps. |
| `MaxEvictionsPerCompaction` | 10 | Most live items evicted per compaction. Expired entries are reaped first and do not count. |
| `EvictionSampleSize` | 5 | Entries sampled to find eviction candidates. |

### Runtime behavior

- **Memory.** Long `FailSafeMaxDuration` values and long sliding caps keep more entries in process memory, and so do background refreshes while they run. Bound memory with `MaxItems`, `MaxMemorySize`, and LRU compaction. Each sweep reaps every expired entry it finds, and a compaction reaps expired entries before it evicts live ones.
- **Lazy eviction.** An entry past its physical expiry stays in memory until a value read or the next sweep reaps it, and an entry a tag or clear invalidated stays until it expires. Every mutation that inspects the current value (`IncrementAsync`, `SetIfHigherAsync`, `SetIfLowerAsync`, `TryReplaceAsync`, `TryReplaceIfEqualAsync`, `RemoveIfEqualAsync`, `SetAddAsync`, `SetRemoveAsync`) treats such an entry as absent, as reads do. A counter or set starts over, as it does on Redis.
- **Null expiration on counters.** A `null` expiration keeps a live counter's expiration on `IncrementAsync`, as Redis `INCRBY` does. On `SetIfHigherAsync` and `SetIfLowerAsync` it stores the new value with no expiration, as Redis `SET` does.
- **Reading a number as another type.** A number read as another numeric type converts with the invariant culture. A `double` or `float` read as `decimal` gives what its text spells, `0.1m` for `0.1`, as `UseRedis` does.
- **What counts and lists see.** `GetCountAsync` and key listing follow physical expiration, so they include entries inside their fail-safe reserve and entries a tag or clear invalidated. `GetAsync`, `GetAllAsync`, `GetByPrefixAsync`, `GetSetAsync`, `GetAllSetMembersAsync`, `ExistsAsync`, and `GetExpirationAsync` follow logical expiration.
- **Markers.** Tag and clear markers are pruned once no entry they could invalidate can still exist. A tagged entry written with no physical expiry turns that pruning off. `FlushAsync` wipes the keyspace and carries forward a monotone flush barrier so an in-flight factory started before the flush cannot commit stale pre-flush data into the fresh cache; `ClearAsync` keeps entries as fail-safe reserves.
- **Events.** `Hit`, `Miss`, `Set`, and `Remove` (`Tier = l1`), `Eviction` with its reason (`expired`, `capacity`, `removed`, or `flushed`, lazy read-path reaps included), and the bulk `RemoveAll`, `RemoveByPrefix`, `RemoveByTag`, `Clear`, and `Flush`. See [Observability](observability.md#events).
- Implements `IBufferCache`. See [Byte payloads](adapters.md#byte-payloads).
- **Registrations.** `IInMemoryCache` as singleton (both `setup.UseInMemory(...)` and `setup.AddMemoryTier(...)`), and a keyed `ICache` under the role key `CacheConstants.MemoryCacheProvider` (`Headless.Caching:Memory`). As the default provider it also registers `ICache` and `ICache<T>`. `setup.AddNamed(name, i => i.UseInMemory(...))` registers a keyed `ICache` under `name`.

### Refuse writes at capacity

Use `InMemoryCacheCapacityPolicy.RejectNewEntries` for entries whose loss is a security failure, such as attempt counters. Under `EvictLru`, a caller who sprays new keys can push out a live lockout.

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.UseInMemory();
    setup.AddNamed("security-limits", instance => instance.UseInMemory(options =>
    {
        options.MaxItems = 100_000;
        options.CapacityPolicy = InMemoryCacheCapacityPolicy.RejectNewEntries;
    }));
});
```

**Verify:** in a test, set `MaxItems` to 1 and write two keys. The second write throws `CacheCapacityExceededException`, and the first key still reads back.

- A write that needs room first frees every entry no read would serve: expired entries, fail-safe reserves past their logical expiry, and entries a tag or clear invalidated. If live entries still leave no room, the write throws `CacheCapacityExceededException`. The message never carries the key.
- At `MaxItems`, you can still update, increment, replace, and remove existing keys. At `MaxMemorySize`, an update that grows the entry is refused too, and the stored value stays.
- `UpsertAllAsync` and `TryInsertAllAsync` throw at the first item that does not fit. The items before it stay stored.
- `GetOrAddAsync` throws after the factory ran when its value does not fit. Keep recomputable data in an `EvictLru` cache.
- Do not use this policy for the local tier of a hybrid cache. A full local tier would fail calls the remote tier can answer.
- Writes and removals run one at a time under this policy. Reads of live entries stay lock-free.
- Size the cap for the live entries you expect. A full cache refuses every new key until an entry expires or is removed. Without `MaxItems` or `MaxMemorySize`, the policy fails options validation.

---

## Headless.Caching.Redis

Distributed cache on StackExchange.Redis for multi-instance applications, and the L2 of a hybrid cache.

### Setup

```bash
dotnet add package Headless.Caching.Redis
```

```csharp
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
var redis = ConnectionMultiplexer.Connect("localhost:6379");

builder.Services.AddSingleton<IConnectionMultiplexer>(redis);

// ConnectionMultiplexer is left unset, so the cache uses the registered IConnectionMultiplexer, the same one
// the Redis distributed-lock provider resolves.
builder.Services.AddHeadlessCaching(setup => setup.UseRedis(options => options.KeyPrefix = "myapp:"));
```

`UseRedis()` and `AddRedisTier()` bind `Headless:Caching:Redis` (`RedisCacheOptions.SectionPath`) when `IConfiguration` is registered in DI; named `UseRedis()` binds `Headless:Caching:Redis:{name}` without inheriting defaults. Every shape, the parameterless and `IConfiguration` ones included, uses the registered `IConnectionMultiplexer` when `ConnectionMultiplexer` is unset. Set it in code to give one cache its own connection. Options validation fails at startup when neither exists. The setup never creates a multiplexer.

**Verify:** the readiness health check `cache-redis` (tags `ready`, `headless`, `redis`) reports Redis reachable; a named instance adds `cache-redis-{name}`. See [Health checks](../utilities.md#health-checks).

Named instances, each with its own multiplexer and prefix; the setup still needs exactly one default `Use*`:

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.UseRedis(options => options.ConnectionMultiplexer = redis);
    setup.AddNamed(
        "sessions",
        i =>
            i.UseRedis(options =>
            {
                options.ConnectionMultiplexer = sessionsRedis;
                options.KeyPrefix = "sessions:";
            })
    );
});

public sealed class SessionService(ICacheProvider cacheProvider)
{
    private readonly ICache _cache = cacheProvider.GetCache("sessions");
}
```

A named Redis instance can use its own value serializer without changing the default cache. `WithSerializer` and `UseRedis` chain in either order. `WithSerializer` has instance, factory, and generic `<TSerializer>()` overloads; an instance without it uses the global `ISerializer`. On a named hybrid it governs L2 only. InMemory never serializes, so it has no `WithSerializer`.

```csharp
builder.Services.AddHeadlessCaching(setup =>
{
    setup.UseRedis(options => options.ConnectionMultiplexer = redis);
    setup.AddNamed(
        "binary-values",
        instance =>
        {
            instance.WithSerializer<MyBinarySerializer>();
            instance.UseRedis(options => options.ConnectionMultiplexer = redis);
        }
    );
});
```

### Configuration

Canonical section `Headless:Caching:Redis` (`RedisCacheOptions.SectionPath`; named instances bind `Headless:Caching:Redis:{name}` via parameterless `UseRedis()`). Ships a generated `ConfigurationSchema.json` for IDE completion.

| Option | Default | Description |
| --- | --- | --- |
| `ConnectionMultiplexer` | The registered `IConnectionMultiplexer` | The StackExchange.Redis multiplexer the cache uses. |
| `KeyPrefix` | `""` | Prefix for all cache keys and for the tag and clear marker keys. |
| `DefaultEntryOptions` | `null` | Default `CacheEntryOptions` for the option-less `GetOrAddAsync` overloads; `null` makes them throw. When set, its `Duration` must be greater than zero, or the host fails to start. |
| `ReadMode` | `CommandFlags.None` | StackExchange.Redis flags for read operations, such as `PreferReplica`. |
| `TagMarkerRefreshWindow` | 2 seconds | How long a tag or clear marker read from Redis is reused before the next read fetches it again, measured on the registered `TimeProvider`. A test with a `FakeTimeProvider` advances it past the window to make one instance see another's invalidation. A longer window saves round trips but delays when this instance sees another instance's invalidation; see [How fast other instances see it](invalidation.md#how-fast-other-instances-see-it). Must be greater than zero. |

### Runtime behavior

- **Timeouts.** StackExchange.Redis takes no `CancellationToken`. Bound Redis calls with `ConfigurationOptions.SyncTimeout` and `AsyncTimeout`. `FactorySoftTimeout` and `FactoryHardTimeout` bound the factory, not Redis.
- **Stored format.** Scalar writes (`UpsertAsync`, `TryInsertAsync`, `TryInsertAllAsync`, `TryReplaceAsync`, `TryReplaceIfEqualAsync`, `UpsertAllAsync`, `UpsertEntryAsync`) store a versioned binary envelope around the serialized value. Do not read a Redis string written by the cache as your payload; only atomic counters (`IncrementAsync`, `SetIfHigherAsync`, `SetIfLowerAsync`) are plain Redis numeric strings. `byte[]` and `string` values skip the serializer.
- **Native values, clear, and flush.** Counters remain numeric strings and sets remain sorted sets at their original keys. Every clear and flush starts a new generation. A primary read samples the generation before a native mutation. A same-slot script compares the generation, applies the operation and records the new entry's generation with its TTL. Reads miss entries from an older generation. Cache instances sharing native keys should all run the updated provider before relying on native clear and flush behavior.
- **Keys that held another kind of value.** When Redis rejects a command because of what a key holds, the provider checks whether every read already misses that entry: a counter or set from an older generation, a set whose members have all expired, or an ordinary value that is logically dead. It deletes such an entry, unless another writer changed it in between, and runs the command again. Only such a call costs extra round trips. A live entry stays, and the call throws `RedisServerException`.
- **Failed clears.** `ClearAsync` hides the ordinary entries first and the counters and sets second, in two writes. When it throws, call it again: only the first write may have landed.
- **Redis ACLs.** Prefix-limited Redis users need access to the data prefix, its generation keys, and the shared count indicator. For `app-a:`, also allow `\0__native:{*}:app-a:*` and `\0__native:{*}:\0__remove:count-mode`, where `\0` denotes a literal NUL. Framed writes and deletes use Lua to remove obsolete generation keys together with the data change. Cache key prefixes may not contain NUL.
- **Physical counts.** `GetCountAsync` includes physically present entries after logical invalidation and excludes internal keys. A prefix count scans matching keys. An unprefixed count scans when database metadata is unknown or variable. After a scan finds only fixed metadata, unprefixed counts use `DBSIZE` and subtract the fixed keys for up to one minute. Expiring that result bounds count drift if Redis evicts the indicator while a writer creates metadata. Upgrade all cache writers that share the database before relying on the fast path.
- **Mixed versions.** An entry in an older or newer envelope version, or a key with no envelope, reads as a miss, not an error, and `GetOrAddAsync` writes it again. A rolling upgrade needs no migration and no deploy order.
- **Null values.** A cached `null` is stored as a flag. The string `"@@NULL"` is an ordinary cached string; only a legacy unframed key holding `"@@NULL"` reads as `null`.
- **TTL.** The key TTL follows physical expiration, so with fail-safe on Redis keeps the key after logical expiry. With sliding expiration the TTL follows the idle deadline. A positive expiration under 1 ms rounds up to 1 ms. An expiration past `DateTime.MaxValue` (`TimeSpan.MaxValue`) stores no expiry.
- **`SetIfHigherAsync` and `SetIfLowerAsync`** on `long` compare and subtract as Lua doubles, exact only up to 2^53.
- **Prefixes are literal.** `RemoveByPrefixAsync`, `GetCountAsync`, `GetAllKeysByPrefixAsync`, and `GetByPrefixAsync` escape `* ? [ ] \` in the `KeyPrefix`, the caller's prefix, and a tenant id, so a prefix such as `a*` never matches `abc:1`.
- **Conditional writes** agree with reads: when `SET NX` is refused because a key holds a logically dead entry, `TryInsertAsync` and `TryInsertAllAsync` overwrite it only while the key still holds those bytes, so a live entry another writer stored in between wins. `TryReplaceAsync`, `TryReplaceIfEqualAsync`, and `RemoveIfEqualAsync` check that the entry is logically present first. Each check costs one extra read.
- **Redis Cluster.** Every operation works on a cluster, tags and `ClearAsync` included. The cache detects a cluster from the first connected server and keeps that answer; while no endpoint is connected it decides again on each call. A bulk call splits into one command per hash slot and keeps at most 16 in flight, so a very large call goes in waves instead of hitting command timeouts. A failing slot does not stop the others: `UpsertAllAsync`, `TryInsertAllAsync`, the bulk reads, `RemoveAllAsync`, and `RemoveByPrefixAsync` finish every other slot (and, for `RemoveByPrefixAsync`, every other primary) before the first failure surfaces.
- **Failed bulk removals.** `RemoveAllAsync` throws when Redis cannot remove some of the keys, on a cluster and on a single server. It tries every batch of keys first and logs each one that failed, so some keys may be gone. Call it again until it succeeds.
- **Scripts.** Lua scripts load in the background after the host starts, onto every writable node of each Redis cache. The warm-up does not hold readiness: a script not yet loaded loads on its first use, which costs that call one extra round trip. A Redis outage at start does not stop the host; the `cache-redis` check reports it.
- **`IRemoteCache` extras.** `GetWithExpirationAsync<T>` and `GetAllWithExpirationAsync<T>` return values with their remaining TTL in one round trip.
- **Events.** `Hit`, `Miss`, `Set`, and `Remove` (`Tier = l2`), and the bulk `RemoveAll`, `RemoveByPrefix`, `RemoveByTag`, `Clear`, and `Flush`. Redis evictions happen on the server, so there is no `Eviction` event. See [Observability](observability.md#events).
- Implements `IBufferCache`; a read copies the value once into the caller's buffer. See [Byte payloads](adapters.md#byte-payloads).
- **Registrations.** `IRemoteCache` as singleton (both `setup.UseRedis(...)` and `setup.AddRedisTier(...)`), and a keyed `ICache` under the role key `CacheConstants.RemoteCacheProvider` (`Headless.Caching:Remote`). As the default provider it also registers `ICache` and `ICache<T>`; `IRemoteCache<T>` does not exist. `setup.AddNamed(name, i => i.UseRedis(...))` registers a keyed `ICache` under `name`, with its own script loading bound to its own multiplexer.

### Redis backplane

`setup.UseRedisBackplane()` sends every hybrid invalidation on one Redis pub/sub channel and subscribes every host to it. Use it when the hosts share Redis and run no message broker; see [Choose a backplane](hybrid.md#choose-a-backplane).

- **Connection and channel.** It uses the default Redis cache's `RedisCacheOptions.ConnectionMultiplexer` (from `UseRedis` or `AddRedisTier`), else the registered `IConnectionMultiplexer`. Building the first hybrid throws `InvalidOperationException` when neither exists. The channel is that cache's `KeyPrefix` followed by `headless.caching.hybrid.invalidation`, so applications sharing one Redis server under different prefixes do not flush each other's L1. Each message is the `CacheInvalidationMessage` as camel-case JSON.
- **Publish.** A publish waits for Redis to accept the `PUBLISH`, so a failure reaches the hybrid's logging, auto-recovery, and `ReThrowBackplaneExceptions`. The caller's token bounds the wait, but the Redis command itself runs on.
- **Subscription.** It starts in the background when the first hybrid is built and retries with a jittered back-off while Redis is unreachable, logging `RedisBackplaneSubscribeRetrying` (`EventId = 20`). The host never waits for it. Messages apply one at a time, in delivery order.
- **Gap flush.** Pub/sub delivers at most once, and only to connected subscribers. The backplane flushes every hybrid's L1 once the first subscription is confirmed. After every `ConnectionRestored` event of the multiplexer it subscribes again, waits for Redis to confirm, and then flushes, logging `RedisBackplaneConnectionRestored` (`EventId = 24`). It reacts to every connection type, because on RESP3 the subscription shares the interactive connection; a spare flush costs one L1 refill from L2.
- **Shutdown.** Disposing the host removes this backplane's subscription only; the shared multiplexer stays open.
- Replaces the `IHybridCacheBackplane` registration (`services.Replace`); a later `Use*Backplane` call replaces it in turn.

**Verify:** at startup with Redis unreachable, the log shows `RedisBackplaneSubscribeRetrying` (`EventId = 20`) until the subscription succeeds.
