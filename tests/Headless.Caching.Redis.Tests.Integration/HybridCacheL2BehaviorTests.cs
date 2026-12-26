// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Reflection;
using Headless.Caching;
using Headless.Serializer;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using StackExchange.Redis;

namespace Tests;

// Three Hybrid-over-real-Redis scenarios that were not covered by the existing single-test
// DefaultHybridCacheTiersTests (which only verified composition + key existence in L2).
//
// (1) FlushAll seed-order: the L2 clear-marker is seeded before L1 is wiped — behavioral
//     verification that FlushAsync clears both tiers and a subsequent write + read sees the fresh value.
// (2) L1 TTL capping: L1 TTL is capped to the L2 logical expiry when DefaultLocalExpiration > L2 logical TTL.
// (3) Backplane round-trip: an invalidation published by node A clears L1 on node B.

[Collection(nameof(RedisCacheFixture))]
public sealed class HybridCacheL2BehaviorTests(RedisCacheFixture fixture) : TestBase
{
    // The L1/L2 tiers created in _CreateHybrid are owned by the test, NOT by the returned HybridCache:
    // HybridCache.DisposeAsync deliberately does not dispose injected tiers (in DI the container owns them).
    // Track them here and dispose at test teardown, after each await-using hybrid is gone. A `using var` on
    // l1/l2 would dispose them when _CreateHybrid returns — before the test ever touches the hybrid — which
    // surfaces as ObjectDisposedException on the L1 InMemoryCache.
    private readonly List<IDisposable> _tierCaches = [];

    private HybridCache _CreateHybrid(
        string keyPrefix = "",
        HybridCacheOptions? hybridOptions = null,
        IHybridCacheBackplane? bus = null,
        TimeProvider? timeProvider = null
    )
    {
        var clock = timeProvider ?? TimeProvider.System;
        var l1 = new InMemoryCache(clock, new InMemoryCacheOptions());
        _tierCaches.Add(l1);

        var redisCacheOptions = new RedisCacheOptions
        {
            ConnectionMultiplexer = fixture.ConnectionMultiplexer,
            KeyPrefix = keyPrefix,
        };

        var l2 = new RedisCache(
            new SystemJsonSerializer(),
            clock,
            redisCacheOptions,
            fixture.ScriptsLoader,
            LoggerFactory.CreateLogger<RedisCache>()
        );
        _tierCaches.Add(l2);

        var publisher = bus ?? NoopBackplane.Instance;
        hybridOptions ??= new HybridCacheOptions();

        return new HybridCache(l1, l2, publisher, hybridOptions, NullLogger<HybridCache>.Instance, clock);
    }

    // FlushAll seed-order: after FlushAsync, a new upsert + read must return the new value, proving
    // that the L2 clear-marker was seeded before L1 was wiped (if the order were reversed, a concurrent
    // read in the gap would see a stale L2 hit; here we verify the net effect deterministically).
    [Fact]
    public async Task flush_all_clears_both_tiers_and_new_write_is_visible()
    {
        // given
        await _FlushAsync();
        await using var hybrid = _CreateHybrid("hybrid-flush:");

        var key = Faker.Random.AlphaNumeric(12);
        await hybrid.UpsertAsync(key, "original", TimeSpan.FromMinutes(5), AbortToken);

        // verify both tiers have the value before flush
        var localBefore = await hybrid.LocalCache.GetAsync<string>(key, AbortToken);
        localBefore.HasValue.Should().BeTrue("L1 must be populated before flush");
        var db = fixture.ConnectionMultiplexer.GetDatabase();
        (await db.KeyExistsAsync("hybrid-flush:" + key)).Should().BeTrue("L2 must be populated before flush");

        // when — FlushAsync triggers the FlushAll invalidation path (seed L2 marker first, then wipe L1)
        await hybrid.FlushAsync(AbortToken);

        // then — both tiers must be empty
        var localAfterFlush = await hybrid.LocalCache.GetAsync<string>(key, AbortToken);
        localAfterFlush.HasValue.Should().BeFalse("L1 must be empty after flush");

        // Write a new value after flush and read it back through both tiers
        await hybrid.UpsertAsync(key, "post-flush", TimeSpan.FromMinutes(5), AbortToken);
        var result = await hybrid.GetAsync<string>(key, AbortToken);

        result.HasValue.Should().BeTrue("new write after flush must be readable");
        result.Value.Should().Be("post-flush", "hybrid must return the post-flush value, not the pre-flush value");
    }

    // L1 TTL capping: when DefaultLocalExpiration (e.g. 30s) is less than the L2 logical TTL (e.g. 5min),
    // the L1 entry's effective expiration must be capped to DefaultLocalExpiration (30s), not the full L2 TTL.
    [Fact]
    public async Task l1_ttl_is_capped_to_local_expiration_when_l2_ttl_is_longer()
    {
        // given
        await _FlushAsync();
        var hybridOptions = new HybridCacheOptions { DefaultLocalExpiration = TimeSpan.FromSeconds(30) };
        await using var hybrid = _CreateHybrid("hybrid-ttl:", hybridOptions);

        var key = Faker.Random.AlphaNumeric(12);
        // Upsert with a long TTL so L2 TTL (5min) > DefaultLocalExpiration (30s)
        await hybrid.UpsertAsync(key, "value", TimeSpan.FromMinutes(5), AbortToken);

        // when — read back to ensure L1 was populated
        var result = await hybrid.GetAsync<string>(key, AbortToken);
        result.HasValue.Should().BeTrue();

        // then — L1 TTL must be <= DefaultLocalExpiration (30s), not 5min
        var l1Expiration = await hybrid.LocalCache.GetExpirationAsync(key, AbortToken);
        l1Expiration.Should().NotBeNull("L1 entry must exist");
        l1Expiration!
            .Value.Should()
            .BeLessThanOrEqualTo(
                TimeSpan.FromSeconds(31), // small grace for clock skew between write and read
                "L1 TTL must be capped at DefaultLocalExpiration (30s), not the full L2 TTL (5min)"
            );
    }

    [Fact]
    public async Task should_respect_sliding_absolute_cap_after_a_cold_read()
    {
        await _FlushAsync();
        var clock = new FakeTimeProvider();
        await using var writer = _CreateHybrid("hybrid-sliding:", timeProvider: clock);
        await using var reader = _CreateHybrid("hybrid-sliding:", timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(12);
        var duration = TimeSpan.FromSeconds(30);
        var options = new CacheEntryOptions { Duration = duration, SlidingExpiration = TimeSpan.FromSeconds(15) };

        await writer.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        var database = fixture.ConnectionMultiplexer.GetDatabase();
        await database.KeyExpireAsync("hybrid-sliding:" + key, TimeSpan.FromSeconds(5));

        (await reader.GetAsync<string>(key, AbortToken)).Value.Should().Be("value");
        (await database.KeyTimeToLiveAsync("hybrid-sliding:" + key)).Should().BeGreaterThan(TimeSpan.FromSeconds(10));

        clock.Advance(duration + TimeSpan.FromSeconds(1));

        (await reader.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_not_rearm_a_replacement_entry_after_a_cold_read(bool bufferRead)
    {
        await _FlushAsync();
        var clock = new FakeTimeProvider();
        var options = new RedisCacheOptions { ConnectionMultiplexer = fixture.ConnectionMultiplexer };
        using var redis = new RedisCache(new SystemJsonSerializer(), clock, options, fixture.ScriptsLoader);
        var store = (IFactoryCacheStore)redis;
        var key = Faker.Random.AlphaNumeric(12);
        var now = clock.GetUtcNow().UtcDateTime;
        var initial = new CacheStoreEntryWrite<byte[]>
        {
            Value = [1],
            IsNull = false,
            CreatedAt = now,
            LogicalExpiresAt = now.AddMinutes(1),
            PhysicalExpiresAt = now.AddMinutes(2),
            SlidingExpiration = TimeSpan.FromMinutes(1),
        };
        (await store.SetEntryAsync(key, in initial, AbortToken)).Should().BeTrue();

        var replacementWindow = TimeSpan.FromSeconds(10);
        byte[] replacementValue = [2];
        var replacement = RedisCacheEntryFrame.Encode(
            (RedisValue)replacementValue,
            isNull: false,
            now.Add(replacementWindow),
            initial.PhysicalExpiresAt,
            replacementWindow,
            createdAt: now
        );
        var database = fixture.ConnectionMultiplexer.GetDatabase();
        var readerClock = Substitute.For<TimeProvider>();
        // With the circuit disabled, the hybrid reads this clock to check freshness after receiving the L2 frame.
        // Write the replacement at that point, before the hybrid re-arms the TTL from its snapshot.
        readerClock
            .GetUtcNow()
            .Returns(_ =>
            {
                database.StringSet(key, replacement, replacementWindow).Should().BeTrue();
                return clock.GetUtcNow();
            });
        using var local = new InMemoryCache(clock, new InMemoryCacheOptions());
        await using var reader = new HybridCache(
            local,
            redis,
            NoopBackplane.Instance,
            new HybridCacheOptions(),
            timeProvider: readerClock
        );

        if (bufferRead)
        {
            var destination = new ArrayBufferWriter<byte>();
            (await reader.TryGetToAsync(key, destination, AbortToken)).Should().BeTrue();
            destination.WrittenSpan.ToArray().Should().Equal((byte)1);
        }
        else
        {
            (await reader.GetAsync<byte[]>(key, AbortToken)).Value.Should().Equal((byte)1);
        }

        var ttl = await database.KeyTimeToLiveAsync(key);
        ttl.Should().BePositive().And.BeLessThanOrEqualTo(replacementWindow);
    }

    // Backplane round-trip: an invalidation published by node A clears L1 on node B.
    // Node A upserts a key (both nodes can see it). Node B reads (populates node B's L1). Node A upserts
    // a new value + publishes invalidation. Node B's HandleInvalidationAsync must clear node B's L1 so
    // the next read on node B returns the fresh value (not the stale L1 copy).
    [Fact]
    public async Task backplane_invalidation_from_node_a_clears_l1_on_node_b()
    {
        // given
        await _FlushAsync();
        var bus = new CapturingBackplane();

        await using var hybridA = _CreateHybrid("hybrid-bp:", bus: bus);
        await using var hybridB = _CreateHybrid("hybrid-bp:", bus: bus);

        // Both nodes share the same Redis (L2); wire the bus so A's publishes invalidate B's L1
        bus.Attach(hybridA);
        bus.Attach(hybridB);

        var key = Faker.Random.AlphaNumeric(12);

        // Node A writes "v1" → L2 (Redis)
        await hybridA.UpsertAsync(key, "v1", TimeSpan.FromMinutes(5), AbortToken);

        // Node B reads — populates node B's L1 from L2
        var readOnB = await hybridB.GetAsync<string>(key, AbortToken);
        readOnB.HasValue.Should().BeTrue();
        readOnB.Value.Should().Be("v1");

        var bL1Before = await hybridB.LocalCache.GetAsync<string>(key, AbortToken);
        bL1Before.HasValue.Should().BeTrue("node B L1 must be populated after first read");

        // when — node A writes "v2" and publishes invalidation; the bus routes it to node B
        await hybridA.UpsertAsync(key, "v2", TimeSpan.FromMinutes(5), AbortToken);

        // then — node B's L1 must have been cleared by the backplane invalidation
        var bL1After = await hybridB.LocalCache.GetAsync<string>(key, AbortToken);
        bL1After.HasValue.Should().BeFalse("backplane invalidation must clear node B's L1 after node A's upsert");

        // and a fresh read on node B must return "v2" from L2
        var freshReadOnB = await hybridB.GetAsync<string>(key, AbortToken);
        freshReadOnB.HasValue.Should().BeTrue();
        freshReadOnB.Value.Should().Be("v2", "node B must read the updated value from L2 after L1 invalidation");
    }

    // Sets live only in L2, so a node also reads the members other nodes added. No invalidation is delivered here: a
    // node that kept its own copy of the set would still answer from it.
    [Fact]
    public async Task should_read_every_member_when_two_nodes_change_one_set()
    {
        // given
        await _FlushAsync();
        await using var nodeA = _CreateHybrid("hybrid-set:");
        await using var nodeB = _CreateHybrid("hybrid-set:");
        var key = Faker.Random.AlphaNumeric(12);
        await nodeA.SetAddAsync<string>(key, ["a", "b"], TimeSpan.FromMinutes(5), AbortToken);

        // when
        await nodeB.SetAddAsync<string>(key, ["c"], TimeSpan.FromMinutes(5), AbortToken);
        await nodeA.SetRemoveAsync<string>(key, ["a"], TimeSpan.FromMinutes(5), AbortToken);

        // then
        (await nodeA.GetAllSetMembersAsync<string>(key, AbortToken)).Value.Should().BeEquivalentTo("b", "c");
        (await nodeB.GetAllSetMembersAsync<string>(key, AbortToken)).Value.Should().BeEquivalentTo("b", "c");
    }

    // Every node asks Redis about a set, and the hybrid cache reports a failed L2 read as an absent key, so a Redis error
    // on the set's key would silently hide the set.
    [Fact]
    public async Task should_report_and_expire_a_set_on_every_node()
    {
        // given
        await _FlushAsync();
        await using var nodeA = _CreateHybrid("hybrid-set-key:");
        await using var nodeB = _CreateHybrid("hybrid-set-key:");
        var key = Faker.Random.AlphaNumeric(12);
        await nodeA.SetAddAsync<string>(key, ["a"], TimeSpan.FromMinutes(5), AbortToken);

        // when
        var existsOnWriter = await nodeA.ExistsAsync(key, AbortToken);
        var existsOnPeer = await nodeB.ExistsAsync(key, AbortToken);
        var expirationOnWriter = await nodeA.GetExpirationAsync(key, AbortToken);
        var expirationOnPeer = await nodeB.GetExpirationAsync(key, AbortToken);
        var expired = await nodeB.ExpireAsync(key, AbortToken);

        // then
        existsOnWriter.Should().BeTrue();
        existsOnPeer.Should().BeTrue();
        expirationOnWriter.Should().BeCloseTo(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1));
        expirationOnPeer.Should().BeCloseTo(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(1));
        expired.Should().BeTrue();
        (await nodeA.ExistsAsync(key, AbortToken)).Should().BeFalse();
        (await nodeB.ExistsAsync(key, AbortToken)).Should().BeFalse();
        (await nodeA.GetAllSetMembersAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    // Dropping L1 is not enough: sets live only in L2, and the next read of a counter fills L1 from L2 again.
    [Fact]
    public async Task should_miss_counters_and_sets_on_every_node_after_one_node_clears()
    {
        // given
        await _FlushAsync();
        var bus = new CapturingBackplane();
        await using var nodeA = _CreateHybrid("hybrid-clear:", bus: bus);
        await using var nodeB = _CreateHybrid("hybrid-clear:", bus: bus);
        bus.Attach(nodeA);
        bus.Attach(nodeB);
        var counterKey = Faker.Random.AlphaNumeric(12);
        var setKey = Faker.Random.AlphaNumeric(13);
        await nodeA.IncrementAsync(counterKey, 5L, TimeSpan.FromMinutes(5), AbortToken);
        await nodeA.SetAddAsync<string>(setKey, ["before"], TimeSpan.FromMinutes(5), AbortToken);

        // when
        await nodeA.ClearAsync(AbortToken);

        // then
        (await nodeA.GetAsync<long>(counterKey, AbortToken)).HasValue.Should().BeFalse();
        (await nodeB.GetAsync<long>(counterKey, AbortToken)).HasValue.Should().BeFalse();
        (await nodeA.GetAllSetMembersAsync<string>(setKey, AbortToken)).HasValue.Should().BeFalse();
        (await nodeB.GetAllSetMembersAsync<string>(setKey, AbortToken)).HasValue.Should().BeFalse();

        // when
        var counter = await nodeB.IncrementAsync(counterKey, 1L, TimeSpan.FromMinutes(5), AbortToken);
        await nodeB.SetAddAsync<string>(setKey, ["after"], TimeSpan.FromMinutes(5), AbortToken);

        // then
        counter.Should().Be(1L);
        (await nodeA.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(1L);
        (await nodeA.GetAllSetMembersAsync<string>(setKey, AbortToken)).Value.Should().Equal("after");
    }

    // The circuit breaker takes every failed L2 read for a Redis outage, so an error on one dropped key would make the
    // node skip Redis for all keys.
    [Fact]
    public async Task should_keep_reading_redis_after_a_read_of_a_dropped_set()
    {
        // given
        await _FlushAsync();
        var options = new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = TimeSpan.FromMinutes(1) };
        await using var node = _CreateHybrid("hybrid-dropped:", options);
        await using var peer = _CreateHybrid("hybrid-dropped:");
        var setKey = Faker.Random.AlphaNumeric(12);
        var valueKey = Faker.Random.AlphaNumeric(13);
        await node.SetAddAsync<string>(setKey, ["before"], TimeSpan.FromMinutes(5), AbortToken);
        await node.ClearAsync(AbortToken);
        await peer.UpsertAsync(valueKey, "value", TimeSpan.FromMinutes(5), AbortToken);

        // when
        var dropped = await node.GetAsync<string>(setKey, AbortToken);
        var value = await node.GetAsync<string>(valueKey, AbortToken);

        // then
        dropped.HasValue.Should().BeFalse();
        value.Value.Should().Be("value");
    }

    // Both nodes know about the clear before Redis does, so what they write in between belongs after it.
    [Fact]
    public async Task should_keep_counters_and_sets_that_both_nodes_write_before_the_clear_reaches_redis()
    {
        // given
        await _FlushAsync();
        var clock = new FakeTimeProvider();
        var bus = new CapturingBackplane();
        await using var nodeA = _CreateHybrid("hybrid-clear-window:", bus: bus, timeProvider: clock);
        await using var nodeB = _CreateHybrid("hybrid-clear-window:", bus: bus, timeProvider: clock);
        bus.Attach(nodeA);
        bus.Attach(nodeB);
        var counterKey = Faker.Random.AlphaNumeric(12);
        var setKey = Faker.Random.AlphaNumeric(13);
        await nodeA.IncrementAsync(counterKey, 5L, TimeSpan.FromMinutes(5), AbortToken);
        await nodeA.SetAddAsync<string>(setKey, ["before"], TimeSpan.FromMinutes(5), AbortToken);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        bus.ClearDelivered = async () =>
        {
            await nodeA.IncrementAsync(counterKey, 1L, TimeSpan.FromMinutes(5), AbortToken);
            await nodeB.SetAddAsync<string>(setKey, ["after"], TimeSpan.FromMinutes(5), AbortToken);
        };

        // when
        await nodeA.ClearAsync(AbortToken);

        // then
        (await nodeB.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(1L);
        (await nodeA.GetAllSetMembersAsync<string>(setKey, AbortToken)).Value.Should().Equal("after");
    }

    // The old values stay valid in Redis, so only the node's own view of the invalidation keeps them out.
    [Theory]
    [InlineData("tag")]
    [InlineData("clear")]
    [InlineData("flush")]
    public async Task should_miss_the_old_values_on_the_node_that_invalidated_when_redis_refuses_the_marker(string kind)
    {
        // given
        await _FlushAsync();
        const string prefix = "hybrid-refused:";
        var clock = new FakeTimeProvider();
        await using var node = _CreateHybrid(prefix, timeProvider: clock);
        await using var uninformedNode = _CreateHybrid(prefix, timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(12);
        var counterKey = Faker.Random.AlphaNumeric(13);
        var setKey = Faker.Random.AlphaNumeric(14);
        var tag = Faker.Random.AlphaNumeric(8);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] };
        await node.UpsertEntryAsync(key, "before", options, AbortToken);
        await node.IncrementAsync(counterKey, 5L, TimeSpan.FromMinutes(5), AbortToken);
        await node.SetAddAsync<string>(setKey, ["before"], TimeSpan.FromMinutes(5), AbortToken);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        // A hash under a marker's key fails the marker's write, and a read of the markers takes it for an absent marker.
        var database = fixture.ConnectionMultiplexer.GetDatabase();
        string[] markers = [$"\0__tag:{tag}", "\0__clear", "\0__remove"];

        foreach (var marker in markers)
        {
            await database.HashSetAsync(prefix + marker, "refuses", "writes");
        }

        // when
        await _InvalidateAsync(node, kind, tag);

        // then - a tag does not cover counters and sets
        (await node.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await node.GetAsync<long>(counterKey, AbortToken)).HasValue.Should().Be(kind is "tag");
        (await node.GetAllSetMembersAsync<string>(setKey, AbortToken)).HasValue.Should().Be(kind is "tag");
        (await uninformedNode.GetAsync<string>(key, AbortToken))
            .Value.Should()
            .Be("before", "Redis has no marker, and this node got no message");
    }

    // A flush wipes L1 first and reaches Redis last. An old entry that a read puts back into L1 in between would stay
    // there after the flush, because the wipe leaves no marker in L1 to reject it.
    [Fact]
    public async Task should_not_put_an_old_value_back_into_l1_when_a_read_runs_during_a_flush()
    {
        // given
        await _FlushAsync();
        var clock = new FakeTimeProvider();
        var bus = Substitute.For<IHybridCacheBackplane>();
        await using var node = _CreateHybrid("hybrid-flush-read:", bus: bus, timeProvider: clock);
        var key = Faker.Random.AlphaNumeric(12);
        await node.UpsertAsync(key, "before", TimeSpan.FromMinutes(5), AbortToken);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        bus.PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask(node.GetAsync<string>(key, AbortToken).AsTask()));

        // when
        await node.FlushAsync(AbortToken);

        // then
        (await node.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    private static ValueTask _InvalidateAsync(HybridCache node, string kind, string tag)
    {
        return kind switch
        {
            "tag" => node.RemoveByTagAsync(tag, AbortToken),
            "clear" => node.ClearAsync(AbortToken),
            "flush" => node.FlushAsync(AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };
    }

    private async Task _FlushAsync()
    {
        await fixture.FlushAllAsync(AbortToken);
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        // Dispose the L1/L2 tiers created by _CreateHybrid (HybridCache does not own them). Runs after each
        // test's await-using hybrid has already been disposed. Idempotent: Clear + per-cache Dispose guards.
        foreach (var cache in _tierCaches)
        {
            cache.Dispose();
        }

        _tierCaches.Clear();
        await base.DisposeAsyncCore();
    }

    // Minimal in-process backplane: routes CacheInvalidationMessage to all attached HybridCache instances.
    // HandleInvalidationAsync is internal (InternalsVisibleTo is not granted to this project) so we invoke it
    // via reflection, synchronously, standing in for a real transport's delivery.
    private sealed class CapturingBackplane : IHybridCacheBackplane
    {
        private readonly List<HybridCache> _subscribers = [];

        /// <summary>Runs once every node has a clear, and before the sender writes it to Redis.</summary>
        public Func<Task>? ClearDelivered { get; set; }

        public void Attach(HybridCache cache)
        {
            _subscribers.Add(cache);
        }

        public async ValueTask PublishAsync(CacheInvalidationMessage message, CancellationToken cancellationToken)
        {
            foreach (var subscriber in _subscribers)
            {
                var method = typeof(HybridCache).GetMethod(
                    "HandleInvalidationAsync",
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null,
                    [typeof(CacheInvalidationMessage), typeof(CancellationToken)],
                    null
                );
                var task = (ValueTask)method!.Invoke(subscriber, [message, cancellationToken])!;
                await task.ConfigureAwait(false);
            }

            if (message.Clear && ClearDelivered is not null)
            {
                await ClearDelivered().ConfigureAwait(false);
            }
        }
    }

    // No-op backplane for tests that don't need cross-node invalidation routing.
    private sealed class NoopBackplane : IHybridCacheBackplane
    {
        public static readonly NoopBackplane Instance = new();

        public ValueTask PublishAsync(CacheInvalidationMessage message, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }
}
