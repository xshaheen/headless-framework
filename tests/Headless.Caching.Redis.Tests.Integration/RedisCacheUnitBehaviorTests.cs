// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Headless.Caching;
using Headless.Redis;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using StackExchange.Redis;

namespace Tests;

public sealed class RedisCacheUnitBehaviorTests : TestBase
{
    [Fact]
    public async Task should_treat_missing_ttl_on_finite_sliding_entry_as_miss_in_get_with_expiration_and_get_all_with_expiration()
    {
        // given - a finite sliding entry whose key disappears between the value read and the TTL/rearm probe
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var encoded = RedisCacheEntryFrame.Encode(
            Encoding.UTF8.GetBytes("hello"),
            isNull: false,
            logicalExpiresAt: now.AddMinutes(1),
            physicalExpiresAt: now.AddMinutes(10),
            slidingExpiration: TimeSpan.FromMinutes(1),
            createdAt: now
        );

        var (multiplexer, database, server) = _CreateMocks();
        database
            .StringGetLeaseAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(_ => Task.FromResult<Lease<byte>?>(_CreateLease((byte[])encoded!)));

        // Sliding rearm script returns -2 (Redis PTTL: key does not exist)
        database
            .ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns(Task.FromResult(RedisResult.Create(-2L)));

        // GetAllWithExpirationAsync reads encoded value in pass 1, then batched KeyTimeToLiveAsync returns null (PTTL -2)
        database
            .StringGetAsync(
                Arg.Is<RedisKey[]>(keys => keys.Length == 1 && keys[0] == "slide-key"),
                Arg.Any<CommandFlags>()
            )
            .Returns(Task.FromResult<RedisValue[]>([encoded]));
        var batch = Substitute.For<IBatch>();
        batch
            .KeyTimeToLiveAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<TimeSpan?>(null));
        database.CreateBatch(Arg.Any<object?>()).Returns(batch);

        using var scripts = new HeadlessRedisScriptsLoader(multiplexer, clock);
        using var cache = new RedisCache(
            new SystemJsonSerializer(),
            clock,
            new RedisCacheOptions { ConnectionMultiplexer = multiplexer },
            scripts
        );

        // when
        var single = await cache.GetWithExpirationAsync<string>("slide-key", AbortToken);
        var bulk = await cache.GetAllWithExpirationAsync<string>(["slide-key"], AbortToken);

        // then
        single.Value.HasValue.Should().BeFalse("PTTL -2 means the sliding key already expired");
        single.Expiration.Should().BeNull();
        bulk.Should()
            .BeEmpty(
                "a finite sliding entry whose follow-up TTL probe returns null disappeared between read and probe"
            );

        // and - when sliding rearm fails (returns null) and KeyTimeToLiveAsync fallback returns null
        database
            .ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns<Task<RedisResult>>(_ =>
                throw new RedisConnectionException(
                    ConnectionFailureType.SocketFailure,
                    CommandFlags.None,
                    "blip",
                    innerException: null,
                    CommandStatus.Unknown
                )
            );
        database
            .KeyTimeToLiveAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<TimeSpan?>(null));

        var fallbackSingle = await cache.GetWithExpirationAsync<string>("slide-key", AbortToken);
        fallbackSingle
            .Value.HasValue.Should()
            .BeFalse("fallback KeyTimeToLiveAsync == null on a finite sliding entry is a miss");
        _ = server;
    }

    [Fact]
    public async Task should_propagate_database_size_failure_in_unprefixed_fixed_metadata_get_count()
    {
        // given - two primaries where one succeeds and the second fails DatabaseSizeAsync
        var endpoint1 = new DnsEndPoint("redis-1", 6379);
        var endpoint2 = new DnsEndPoint("redis-2", 6379);
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var database = Substitute.For<IDatabase>();
        var server1 = Substitute.For<IServer>();
        var server2 = Substitute.For<IServer>();

        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        multiplexer.GetEndPoints(Arg.Any<bool>()).Returns([endpoint1, endpoint2]);
        multiplexer.GetServer(endpoint1, Arg.Any<object?>()).Returns(server1);
        multiplexer.GetServer(endpoint2, Arg.Any<object?>()).Returns(server2);
        multiplexer.HashSlot(Arg.Any<RedisKey>()).Returns(-1);

        database.StringGetAsync(Arg.Any<RedisKey>(), CommandFlags.DemandMaster).Returns((RedisValue)"fixed");
        database.KeyExistsAsync(Arg.Any<RedisKey>(), CommandFlags.DemandMaster).Returns(false);

        server1.DatabaseSizeAsync().Returns(Task.FromResult(10L));
        server2
            .DatabaseSizeAsync()
            .Returns<Task<long>>(_ =>
                throw new RedisConnectionException(
                    ConnectionFailureType.UnableToConnect,
                    CommandFlags.None,
                    "shard down",
                    innerException: null,
                    CommandStatus.Unknown
                )
            );

        using var scripts = new HeadlessRedisScriptsLoader(multiplexer);
        using var cache = new RedisCache(
            new SystemJsonSerializer(),
            new FakeTimeProvider(),
            new RedisCacheOptions { ConnectionMultiplexer = multiplexer },
            scripts
        );

        // when
        var act = () => cache.GetCountAsync(cancellationToken: AbortToken).AsTask();

        // then
        await act.Should().ThrowAsync<RedisConnectionException>().WithMessage("*shard down*");
    }

    [Fact]
    public async Task should_apply_configured_read_mode_to_key_time_to_live_probes()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var slidingFrame = RedisCacheEntryFrame.Encode(
            Encoding.UTF8.GetBytes("v"),
            isNull: false,
            logicalExpiresAt: now.AddMinutes(1),
            physicalExpiresAt: now.AddMinutes(10),
            slidingExpiration: TimeSpan.FromMinutes(1),
            createdAt: now
        );

        var (multiplexer, database, _) = _CreateMocks();
        database
            .KeyTimeToLiveAsync(Arg.Any<RedisKey>(), CommandFlags.DemandReplica)
            .Returns(Task.FromResult<TimeSpan?>(TimeSpan.FromSeconds(42)));
        database
            .KeyTimeToLiveAsync(Arg.Any<RedisKey>(), CommandFlags.None)
            .Returns<Task<TimeSpan?>>(_ =>
                throw new InvalidOperationException("ReadMode was omitted on KeyTimeToLiveAsync")
            );

        // Force sliding rearm to return null so GetWithExpirationAsync takes the KeyTimeToLiveAsync fallback
        database
            .ScriptEvaluateAsync(Arg.Any<LoadedLuaScript>(), Arg.Any<object>())
            .Returns<Task<RedisResult>>(_ =>
                throw new RedisConnectionException(
                    ConnectionFailureType.SocketFailure,
                    CommandFlags.None,
                    "skip",
                    innerException: null,
                    CommandStatus.Unknown
                )
            );

        using var scripts = new HeadlessRedisScriptsLoader(multiplexer, clock);
        using var cache = new RedisCache(
            new SystemJsonSerializer(),
            clock,
            new RedisCacheOptions { ConnectionMultiplexer = multiplexer, ReadMode = CommandFlags.DemandReplica },
            scripts
        );

        // when - unframed key
        database
            .StringGetLeaseAsync(Arg.Any<RedisKey>(), CommandFlags.DemandReplica)
            .Returns(_ => Task.FromResult<Lease<byte>?>(_CreateLease("42"u8.ToArray())));

        var unframedExp = await cache.GetExpirationAsync("raw-key", AbortToken);
        var unframedWithExp = await cache.GetWithExpirationAsync<long>("raw-key", AbortToken);

        // and - sliding key
        database
            .StringGetLeaseAsync(Arg.Any<RedisKey>(), CommandFlags.DemandReplica)
            .Returns(_ => Task.FromResult<Lease<byte>?>(_CreateLease((byte[])slidingFrame!)));

        var slidingExp = await cache.GetExpirationAsync("slide-key", AbortToken);
        var slidingWithExp = await cache.GetWithExpirationAsync<string>("slide-key", AbortToken);

        // then
        unframedExp.Should().Be(TimeSpan.FromSeconds(42));
        unframedWithExp.Expiration.Should().Be(TimeSpan.FromSeconds(42));
        slidingExp.Should().Be(TimeSpan.FromSeconds(42));
        slidingWithExp.Expiration.Should().Be(TimeSpan.FromSeconds(42));
    }

    [Fact]
    public async Task should_round_sub_millisecond_positive_expiration_up_to_one_millisecond_in_set_add()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var (multiplexer, database, _) = _CreateMocks();
        var capturedTtls = new List<long>();

        database
            .ScriptEvaluateAsync(
                Arg.Any<string>(),
                Arg.Any<RedisKey[]>(),
                Arg.Any<RedisValue[]>(),
                Arg.Any<CommandFlags>()
            )
            .Returns(call =>
            {
                var values = call.ArgAt<RedisValue[]>(2);
                capturedTtls.Add((long)values[1]);
                return Task.FromResult(RedisResult.Create([RedisResult.Create(1L), RedisResult.Create(0L)]));
            });

        using var scripts = new HeadlessRedisScriptsLoader(multiplexer, clock);
        using var cache = new RedisCache(
            new SystemJsonSerializer(),
            clock,
            new RedisCacheOptions { ConnectionMultiplexer = multiplexer },
            scripts
        );

        // when
        await cache.SetAddAsync("sub-ms-1", ["a"], TimeSpan.FromTicks(1), AbortToken);
        await cache.SetAddAsync("sub-ms-2", ["b"], TimeSpan.FromMicroseconds(500), AbortToken);

        // then - positive sub-millisecond expirations round up to 1 ms instead of truncating to 0 ms
        capturedTtls.Should().Equal(1L, 1L);
    }

    [Fact]
    public async Task should_read_from_primary_in_expire_async_regardless_of_read_mode()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var (multiplexer, database, _) = _CreateMocks();
        database
            .StringGetAsync(Arg.Any<RedisKey>(), CommandFlags.DemandReplica)
            .Returns<Task<RedisValue>>(_ =>
                throw new InvalidOperationException("ExpireAsync must read from primary, not replica")
            );
        database
            .StringGetAsync(Arg.Any<RedisKey>(), CommandFlags.DemandMaster)
            .Returns(Task.FromResult(RedisValue.Null));

        using var scripts = new HeadlessRedisScriptsLoader(multiplexer, clock);
        using var cache = new RedisCache(
            new SystemJsonSerializer(),
            clock,
            new RedisCacheOptions { ConnectionMultiplexer = multiplexer, ReadMode = CommandFlags.DemandReplica },
            scripts
        );

        // when
        var expired = await cache.ExpireAsync("missing", AbortToken);

        // then
        expired.Should().BeFalse();
        await database.Received(1).StringGetAsync((RedisKey)"missing", CommandFlags.DemandMaster);
    }

    [Fact]
    public async Task should_read_native_redis_counters_without_routing_through_binary_value_serializer()
    {
        // given - a binary serializer that mimics MessagePack positive fixint (byte 0x35 for ASCII '5' -> 53)
        var binarySerializer = new AsciiByteAsFixIntSerializer();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var (multiplexer, database, _) = _CreateMocks();

        database
            .StringGetLeaseAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(_ => Task.FromResult<Lease<byte>?>(_CreateLease("5"u8.ToArray())));
        database
            .StringGetAsync(
                Arg.Is<RedisKey[]>(keys => keys.Length == 1 && keys[0] == "counter"),
                Arg.Any<CommandFlags>()
            )
            .Returns(Task.FromResult<RedisValue[]>([(RedisValue)"5"]));
        database
            .KeyTimeToLiveAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<TimeSpan?>(TimeSpan.FromMinutes(5)));
        var batch = Substitute.For<IBatch>();
        batch
            .KeyTimeToLiveAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
            .Returns(Task.FromResult<TimeSpan?>(TimeSpan.FromMinutes(5)));
        database.CreateBatch(Arg.Any<object?>()).Returns(batch);

        using var scripts = new HeadlessRedisScriptsLoader(multiplexer, clock);
        using var cache = new RedisCache(
            binarySerializer,
            clock,
            new RedisCacheOptions { ConnectionMultiplexer = multiplexer },
            scripts
        );

        // when - read the plain Redis numeric string "5" through every read path
        var single = await cache.GetAsync<long>("counter", AbortToken);
        var singleInt = await cache.GetAsync<int>("counter", AbortToken);
        var all = await cache.GetAllAsync<long>(["counter"], AbortToken);
        var withExp = await cache.GetWithExpirationAsync<long>("counter", AbortToken);
        var allWithExp = await cache.GetAllWithExpirationAsync<long>(["counter"], AbortToken);
        var storeEntry = await ((IFactoryCacheStore)cache).TryGetEntryAsync<long>("counter", default, AbortToken);

        // then - every path parses the ASCII counter "5" as 5 (never 53 from binary serializer)
        single.HasValue.Should().BeTrue();
        single.Value.Should().Be(5L);
        singleInt.Value.Should().Be(5);
        all["counter"].Value.Should().Be(5L);
        withExp.Value.Value.Should().Be(5L);
        allWithExp["counter"].Value.Value.Should().Be(5L);
        storeEntry.Found.Should().BeTrue();
        storeEntry.Value.Should().Be(5L);
    }

    [Fact]
    public async Task should_preserve_concurrently_raised_tag_marker_during_marker_cache_cap_eviction()
    {
        // given - populate _markerCache past _MarkerCacheMaxEntries with absent entries
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        var (multiplexer, _, _) = _CreateMocks();
        using var scripts = new HeadlessRedisScriptsLoader(multiplexer, clock);
        using var cache = new RedisCache(
            new SystemJsonSerializer(),
            clock,
            new RedisCacheOptions { ConnectionMultiplexer = multiplexer },
            scripts
        );

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var markerCache =
            (ConcurrentDictionary<string, (long MarkerMs, long FetchedTicks)>)
                typeof(RedisCache).GetField("_markerCache", flags)!.GetValue(cache)!;
        var evictMethod = typeof(RedisCache).GetMethod("_EvictMarkerCacheToCap", flags)!;

        // Pre-fill 105,000 absent entries; keys "race-0" .. "race-4999" have the oldest FetchedTicks (0)
        // so Array.Sort always places them at the front of the eviction slice.
        const int raceKeys = 5_000;
        const int maxEntries = 100_000;

        for (var i = 0; i < raceKeys; i++)
        {
            markerCache[$"race-{i}"] = (-1L, 0L);
        }

        for (var i = 0; i < maxEntries; i++)
        {
            markerCache[$"pad-{i}"] = (-1L, 1_000L + i);
        }

        // when - pre-start a dedicated OS thread ready to raise the oldest absent entries as soon as eviction starts
        // so ThreadPool queuing cannot starve the raiser past the eviction window
        var raiserReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var evictRunning = 0;
        var evictFinished = 0;
        var raisedTags = new ConcurrentBag<string>();

        var raiseTask = Task.Factory.StartNew(
            () =>
            {
                raiserReady.SetResult();

                while (Volatile.Read(ref evictRunning) == 0)
                {
                    Thread.SpinWait(1);
                }

                for (var idx = 0; idx < raceKeys && Volatile.Read(ref evictFinished) == 0; idx++)
                {
                    var tag = $"race-{idx}";
                    cache.SeedTagMarker(tag, clock.GetUtcNow());
                    raisedTags.Add(tag);
                }
            },
            AbortToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        );

        await raiserReady.Task.Bounded();
        Volatile.Write(ref evictRunning, 1);

        try
        {
            evictMethod.Invoke(cache, parameters: null);
        }
        finally
        {
            Volatile.Write(ref evictFinished, 1);
        }

        await raiseTask;
        raisedTags.Should().NotBeEmpty();

        // then - no entry that was raised to a live invalidation floor before eviction touched it may be dropped
        foreach (var tag in raisedTags)
        {
            markerCache
                .TryGetValue(tag, out var entry)
                .Should()
                .BeTrue(
                    $"raised marker '{tag}' must not be evicted by an unconditional TryRemove over a stale absent snapshot"
                );
            entry.MarkerMs.Should().BePositive();
        }
    }

    private static (IConnectionMultiplexer Multiplexer, IDatabase Database, IServer Server) _CreateMocks()
    {
        var endpoint = new DnsEndPoint("redis-primary", 6379);
        var multiplexer = Substitute.For<IConnectionMultiplexer>();
        var database = Substitute.For<IDatabase>();
        var server = Substitute.For<IServer>();

        multiplexer.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(database);
        multiplexer.GetEndPoints(Arg.Any<bool>()).Returns([endpoint]);
        multiplexer.GetServer(endpoint, Arg.Any<object?>()).Returns(server);
        multiplexer.HashSlot(Arg.Any<RedisKey>()).Returns(-1);
        server.IsConnected.Returns(true);
        server.IsReplica.Returns(false);

        // Default marker reads: return matching-length null array for any MGET
        database
            .StringGetAsync(Arg.Any<RedisKey[]>(), Arg.Any<CommandFlags>())
            .Returns(call => Task.FromResult(new RedisValue[call.ArgAt<RedisKey[]>(0).Length]));
        database.StringGetAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>()).Returns(Task.FromResult(RedisValue.Null));

        return (multiplexer, database, server);
    }

    private static Lease<byte> _CreateLease(byte[] bytes)
    {
        var lease = Lease<byte>.Create(bytes.Length, clear: false);
        bytes.CopyTo(lease.Span);
        return lease;
    }

    /// <summary>Simulates MessagePack's positive-fixint decoding of a single ASCII byte (e.g. '5' = 0x35 = 53).</summary>
    private sealed class AsciiByteAsFixIntSerializer : ISerializer
    {
        public T? Deserialize<T>(ReadOnlyMemory<byte> data)
        {
            if (typeof(T) == typeof(long))
            {
                return (T)(object)(long)data.Span[0];
            }

            if (typeof(T) == typeof(int))
            {
                return (T)(object)(int)data.Span[0];
            }

            throw new NotSupportedException();
        }

        public T? Deserialize<T>(in ReadOnlySequence<byte> data) => Deserialize<T>(data.ToArray());

        public object Deserialize(ReadOnlyMemory<byte> data, Type type) => throw new NotSupportedException();

        public object Deserialize(in ReadOnlySequence<byte> data, Type type) => throw new NotSupportedException();

        public void Serialize<T>(T value, IBufferWriter<byte> output) => throw new NotSupportedException();

        public void Serialize(object? value, IBufferWriter<byte> output) => throw new NotSupportedException();
    }
}
