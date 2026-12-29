// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using Headless.Caching;

namespace Tests;

public sealed class HybridCacheTagTests : HybridCacheTestBase
{
    [Fact]
    public async Task should_publish_tag_invalidation_when_removing_by_tag()
    {
        // given
        var (cache, _, _, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<string?>("value"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // when
        await cache.RemoveByTagAsync(tag, AbortToken);

        // then
        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Tag == tag && m.Key == null && !m.FlushAll && !m.Clear),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData("tag")]
    [InlineData("clear")]
    [InlineData("flush")]
    public async Task should_seed_l2_marker_when_receiving_foreign_invalidation(string kind)
    {
        // given — a peer's tag, clear, or flush invalidation arrives over the backplane
        var (cache, _, l2, _) = CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);
        var at = FakeTime.GetUtcNow();
        var message = kind switch
        {
            "tag" => new CacheInvalidationMessage
            {
                InstanceId = "other-instance",
                Tag = tag,
                Timestamp = at,
            },
            "clear" => new CacheInvalidationMessage
            {
                InstanceId = "other-instance",
                Clear = true,
                Timestamp = at,
            },
            "flush" => new CacheInvalidationMessage
            {
                InstanceId = "other-instance",
                FlushAll = true,
                Timestamp = at,
            },
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
        };

        // when
        await cache.HandleInvalidationAsync(message, AbortToken);

        // then — receiver seeds the matching L2 marker cache immediately
        switch (kind)
        {
            case "tag":
                l2.SeededTagMarkers.Should().ContainSingle().Which.Should().Be((tag, at));
                break;
            case "clear":
                l2.SeededClearMarkers.Should().ContainSingle().Which.Should().Be(at);
                break;
            case "flush":
                l2.SeededRemoveMarkers.Should().ContainSingle().Which.Should().Be(at);
                break;
        }
    }

    // A read that runs between the two steps misses L1. It would fill L1 with the old entry again if L2's view did not
    // have the invalidation yet, and a wiped L1 has no marker left that could reject that entry.
    [Theory]
    [InlineData("tag", false)]
    [InlineData("tag", true)]
    [InlineData("clear", false)]
    [InlineData("clear", true)]
    [InlineData("flush", false)]
    [InlineData("flush", true)]
    public async Task should_seed_l2_marker_before_l1_when_invalidating(string kind, bool byPeer)
    {
        // given
        var l1 = Substitute.For<IInMemoryCache, ISeedableTagMarkerCache>();
        var l2 = CreateRemoteAdapter();
        var cache = CreateHybridCache(l1, l2);
        var tag = Faker.Random.AlphaNumeric(8);
        var at = FakeTime.GetUtcNow();
        var steps = new List<string>();
        ((ISeedableTagMarkerCache)l1)
            .When(x => x.SeedTagMarker(tag, at))
            .Do(_ => steps.Add(l2.SeededTagMarkers.Contains((tag, at)) ? "l2, l1" : "l1"));
        ((ISeedableTagMarkerCache)l1)
            .When(x => x.SeedClearMarker(at))
            .Do(_ => steps.Add(l2.SeededClearMarkers.Contains(at) ? "l2, l1" : "l1"));
        l1.FlushAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                steps.Add(l2.SeededRemoveMarkers.Contains(at) ? "l2, l1" : "l1");
                return ValueTask.CompletedTask;
            });

        // when
        if (byPeer)
        {
            var message = new CacheInvalidationMessage
            {
                InstanceId = "other-instance",
                Tag = kind is "tag" ? tag : null,
                Clear = kind is "clear",
                FlushAll = kind is "flush",
                Timestamp = at,
            };
            await cache.HandleInvalidationAsync(message, AbortToken);
        }
        else
        {
            await (
                kind switch
                {
                    "tag" => cache.RemoveByTagAsync(tag, AbortToken),
                    "clear" => cache.ClearAsync(AbortToken),
                    _ => cache.FlushAsync(AbortToken),
                }
            );
        }

        // then
        steps.Should().Equal("l2, l1");
    }

    [Fact]
    public async Task should_publish_clear_when_clearing()
    {
        // given
        var (cache, _, _, publisher) = CreateCache();

        // when
        await cache.ClearAsync(AbortToken);

        // then — Clear is distinct from FlushAll
        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Clear && !m.FlushAll && m.Tag == null && m.Key == null),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_remove_both_tiers_when_removing_by_tag()
    {
        // given
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<string?>("value"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // when — advance so the marker postdates the entry's birth time
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // then
        (await l1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        (await l2.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Theory]
    [InlineData("instance-2", false, 1L)]
    [InlineData("instance-1", true, 0L)]
    public async Task should_handle_received_tag_invalidation_by_origin(
        string senderInstanceId,
        bool expectL1Retained,
        long expectedInvalidateCalls
    )
    {
        // given — entry promoted into L1 with its tags
        var (cache, l1, _, _) = CreateCache(new HybridCacheOptions { InstanceId = "instance-1" });
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);

        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<string?>("value"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );

        // when — advance so a foreign receiver's marker bump postdates the entry
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = senderInstanceId, Tag = tag },
            AbortToken
        );

        // then
        (await l1.GetAsync<string>(key, AbortToken)).HasValue.Should().Be(expectL1Retained);
        cache.InvalidateCacheCalls.Should().Be(expectedInvalidateCalls);
    }

    [Fact]
    public async Task should_logically_clear_l1_when_clear_invalidation_received()
    {
        // given
        var (cache, l1, _, _) = CreateCache(new HybridCacheOptions { InstanceId = "instance-1" });
        var key = Faker.Random.AlphaNumeric(10);
        await cache.GetOrAddAsync(
            key,
            _ => ValueTask.FromResult<string?>("value"),
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
            AbortToken
        );

        // when — advance so the clear marker postdates the entry
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = "instance-2", Clear = true },
            AbortToken
        );

        // then
        (await l1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_invalidate_buffer_cold_seeded_entry_when_removing_by_tag()
    {
        // given — a tagged byte[] entry lives in L2 only
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var payload = Faker.Random.Bytes(16);

        await l2.UpsertEntryAsync(
            key,
            payload,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] },
            AbortToken
        );
        (await l1.GetAsync<byte[]>(key, AbortToken)).HasValue.Should().BeFalse("the seed must start with an empty L1");

        // when — buffer cold path seeds L1 with value AND tag metadata, then tag is invalidated
        var coldReader = new ArrayBufferWriter<byte>();
        (await cache.TryGetToAsync(key, coldReader, AbortToken)).Should().BeTrue();
        coldReader.WrittenSpan.ToArray().Should().Equal(payload);

        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // then — buffer-seeded L1 entry carries the tag and misses on both buffer and generic paths
        var afterEvict = new ArrayBufferWriter<byte>();
        (await cache.TryGetToAsync(key, afterEvict, AbortToken)).Should().BeFalse();
        (await cache.GetAsync<byte[]>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_invalidate_generic_cold_seeded_entry_when_removing_by_tag()
    {
        // given — a tagged entry lives in L2 only
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var tag = Faker.Random.AlphaNumeric(8);
        var value = Faker.Random.Word();
        var createdAt = FakeTime.GetUtcNow().UtcDateTime.AddSeconds(-5);

        await PlantEntryAsync(
            l2,
            key,
            value,
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(5),
            tags: [tag],
            createdAt: createdAt
        );
        (await l1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse("the seed must start with an empty L1");

        // when — generic cold read seeds L1 with value and tag metadata, then tag is invalidated
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be(value);
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // then
        (await l1.GetAsync<string>(key, AbortToken))
            .HasValue.Should()
            .BeFalse("the cold seed must carry the tag so RemoveByTag can invalidate the L1 copy");
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_invalidate_generic_bulk_cold_seeded_entries_when_removing_by_tag()
    {
        // given — two tagged entries live in L2 only
        var (cache, l1, l2, _) = CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);
        var key1 = Faker.Random.AlphaNumeric(10);
        var key2 = Faker.Random.AlphaNumeric(10);
        var value1 = Faker.Random.Int(1, 1000);
        var value2 = Faker.Random.Int(1001, 2000);
        var createdAt = FakeTime.GetUtcNow().UtcDateTime.AddSeconds(-5);
        (string Key, int Value)[] seeded = [(key1, value1), (key2, value2)];

        foreach (var (key, value) in seeded)
        {
            await PlantEntryAsync(
                l2,
                key,
                value,
                TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(5),
                tags: [tag],
                createdAt: createdAt
            );
            (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse("the seed must start with an empty L1");
        }

        // when — bulk cold read seeds L1 copies with their tags, then tag is invalidated
        var cold = await cache.GetAllAsync<int>([key1, key2], AbortToken);
        cold[key1].Value.Should().Be(value1);
        cold[key2].Value.Should().Be(value2);

        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync(tag, AbortToken);

        // then
        (await l1.GetAsync<int>(key1, AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>(key2, AbortToken)).HasValue.Should().BeFalse();

        var afterEvict = await cache.GetAllAsync<int>([key1, key2], AbortToken);
        afterEvict[key1].HasValue.Should().BeFalse();
        afterEvict[key2].HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_issue_a_single_bulk_l2_read_for_a_cold_bulk_get_over_many_tagged_keys()
    {
        // given — 50 tagged entries live in L2 only (#554: bulk cold read must be O(1), not O(N) fan-out)
        var (cache, _, l2, _) = CreateCache();
        var tag = Faker.Random.AlphaNumeric(8);
        var createdAt = FakeTime.GetUtcNow().UtcDateTime.AddSeconds(-5);
        var expected = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < 50; i++)
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"{Faker.Random.AlphaNumeric(10)}{i}");
            expected[key] = i;
            await PlantEntryAsync(
                l2,
                key,
                i,
                TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(5),
                tags: [tag],
                createdAt: createdAt
            );
        }

        l2.TryGetEntryCalls.Should().Be(0);
        l2.TryGetAllEntriesCalls.Should().Be(0);

        // when
        var cold = await cache.GetAllAsync<int>([.. expected.Keys], AbortToken);

        // then — every key resolved through one bulk framed read
        cold.Should().HaveCount(expected.Count);

        foreach (var (key, value) in expected)
        {
            cold[key].Value.Should().Be(value);
        }

        l2.TryGetAllEntriesCalls.Should().Be(1, "the whole cold batch resolves through one bulk L2 read");
        l2.TryGetEntryCalls.Should().Be(0, "no per-key framed fan-out is issued for the bulk cold read");
    }

    [Fact]
    public async Task should_only_invalidate_entries_carrying_the_removed_tag()
    {
        // given — three keys carrying the same tag set
        var (cache, l1, l2, _) = CreateCache();
        string[] keys = ["foo", "bar", "baz"];
        string[] tags = ["x", "y", "z"];

        foreach (var key in keys)
        {
            await cache.GetOrAddAsync(
                key,
                _ => ValueTask.FromResult<string?>("value"),
                new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = tags },
                AbortToken
            );
        }

        // when — invalidating an unrelated tag leaves every entry intact
        await cache.RemoveByTagAsync("blah", AbortToken);

        foreach (var key in keys)
        {
            (await l1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeTrue("no-op removal must not evict L1");
            (await l2.GetAsync<string>(key, AbortToken)).HasValue.Should().BeTrue("no-op removal must not evict L2");
        }

        // when — invalidating a shared tag invalidates every entry on both tiers
        FakeTime.Advance(TimeSpan.FromMilliseconds(10));
        await cache.RemoveByTagAsync("y", AbortToken);

        foreach (var key in keys)
        {
            (await l1.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
            (await l2.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_accept_and_serve_l1_direct_writes_after_clock_ahead_peer_flush_or_clear(bool flushAll)
    {
        // given — peer invalidation arrives with a timestamp 30s ahead of this node's local clock
        var (cache, l1, _, _) = CreateCache();
        var futureTimestamp = FakeTime.GetUtcNow() + TimeSpan.FromSeconds(30);
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage
            {
                InstanceId = "clock-ahead-peer",
                FlushAll = flushAll,
                Clear = !flushAll,
                Timestamp = futureTimestamp,
            },
            AbortToken
        );

        var ttl = TimeSpan.FromMinutes(5);

        // when / then — direct L1 writes succeed and stay readable on the lagging node
        (await l1.UpsertAsync("upsert", "v1", ttl, AbortToken)).Should().BeTrue();
        (await l1.GetAsync<string>("upsert", AbortToken)).Value.Should().Be("v1");

        (
            await l1.UpsertAllAsync(
                new Dictionary<string, string>(StringComparer.Ordinal) { ["upsert-all"] = "v2" },
                ttl,
                AbortToken
            )
        )
            .Should()
            .Be(1);
        (await l1.GetAsync<string>("upsert-all", AbortToken)).Value.Should().Be("v2");

        (await l1.TryInsertAsync("try-insert", "v3", ttl, AbortToken)).Should().BeTrue();
        (await l1.GetAsync<string>("try-insert", AbortToken)).Value.Should().Be("v3");

        (
            await l1.TryInsertAllAsync(
                new Dictionary<string, string>(StringComparer.Ordinal) { ["try-insert-all"] = "v4" },
                ttl,
                AbortToken
            )
        )
            .Should()
            .Be(1);
        (await l1.GetAsync<string>("try-insert-all", AbortToken)).Value.Should().Be("v4");

        (await l1.TryReplaceAsync("upsert", "v1-replaced", ttl, AbortToken)).Should().BeTrue();
        (await l1.GetAsync<string>("upsert", AbortToken)).Value.Should().Be("v1-replaced");

        (await l1.TryReplaceIfEqualAsync("upsert", "v1-replaced", "v1-cas", ttl, AbortToken)).Should().BeTrue();
        (await l1.GetAsync<string>("upsert", AbortToken)).Value.Should().Be("v1-cas");
    }
}
