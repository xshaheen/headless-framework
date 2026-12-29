// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class HybridCacheTests : HybridCacheTestBase
{
    #region GetOrAddAsync - Basic

    [Fact]
    public async Task should_return_value_from_l1_when_exists_in_l1()
    {
        // given
        var (cache, l1, _, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        await l1.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        var factoryCalled = false;

        // when
        var result = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCalled = true;
                return new ValueTask<int?>(999);
            },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(value);
        factoryCalled.Should().BeFalse("factory should not be called on L1 hit");
        cache.LocalCacheHits.Should().Be(1);
    }

    [Fact]
    public async Task should_return_value_from_l2_and_populate_l1_when_l1_miss_but_l2_hit()
    {
        // given
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        await l2.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        var factoryCalled = false;

        // when
        var result = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCalled = true;
                return new ValueTask<int?>(999);
            },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(value);
        factoryCalled.Should().BeFalse("factory should not be called on L2 hit");

        var l1Result = await l1.GetAsync<int>(key, AbortToken);
        l1Result.HasValue.Should().BeTrue();
        l1Result.Value.Should().Be(value);
    }

    [Fact]
    public async Task should_round_trip_entry_metadata_through_composite_store()
    {
        // given
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var now = FakeTime.GetUtcNow().UtcDateTime;
        var entry = new CacheStoreEntryWrite<int>
        {
            Value = Faker.Random.Int(1, 100),
            IsNull = false,
            LogicalExpiresAt = now.AddMinutes(5),
            PhysicalExpiresAt = now.AddMinutes(10),
            EagerRefreshAt = now.AddMinutes(4),
            ETag = "W/\"v42\"",
            LastModifiedAt = now.AddMinutes(-30),
            Tags = ["tenant:1", "products"],
        };

        // when — write through the composite store (both tiers), then read it back
        await ((IFactoryCacheStore)cache).SetEntryAsync(key, in entry, AbortToken);
        var roundTripped = await ((IFactoryCacheStore)cache).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);
        var l1Entry = await ((IFactoryCacheStore)l1).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);
        var l2Entry = await ((IFactoryCacheStore)l2).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);

        // then — composite read and both tiers persist the metadata unchanged
        roundTripped.Found.Should().BeTrue();
        roundTripped.Value.Should().Be(entry.Value);

        CacheStoreEntry<int>[] observed = [roundTripped, l1Entry, l2Entry];

        foreach (var item in observed)
        {
            item.ETag.Should().Be(entry.ETag);
            item.EagerRefreshAt.Should().Be(entry.EagerRefreshAt);
            item.LastModifiedAt.Should().Be(entry.LastModifiedAt);
            item.Tags.Should().BeEquivalentTo("tenant:1", "products");
        }
    }

    [Fact]
    public async Task should_return_fresh_l2_value_when_l1_has_stale_reserve()
    {
        // given
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var staleValue = Faker.Random.Int(1, 100);
        var freshValue = Faker.Random.Int(101, 200);
        await PlantEntryAsync(l1, key, staleValue, TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(5));
        await l2.UpsertAsync(key, freshValue, TimeSpan.FromMinutes(5), AbortToken);
        var factoryCalled = false;

        // when
        var result = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCalled = true;
                return new ValueTask<int?>(999);
            },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(freshValue);
        factoryCalled.Should().BeFalse("a fresh L2 value should win over a stale L1 reserve");
    }

    [Fact]
    public async Task should_call_factory_and_populate_both_caches_when_complete_miss()
    {
        // given
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        var factoryCallCount = 0;

        // when
        var result = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCallCount++;
                return new ValueTask<int?>(value);
            },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(value);
        factoryCallCount.Should().Be(1);

        var l1Result = await l1.GetAsync<int>(key, AbortToken);
        l1Result.HasValue.Should().BeTrue();
        l1Result.Value.Should().Be(value);

        var l2Result = await l2.GetAsync<int>(key, AbortToken);
        l2Result.HasValue.Should().BeTrue();
        l2Result.Value.Should().Be(value);
    }

    [Fact]
    public async Task should_use_local_expiration_for_l1_when_configured()
    {
        // given
        var localExpiration = TimeSpan.FromMinutes(1);
        var l2Expiration = TimeSpan.FromMinutes(10);
        var (cache, l1, l2, _) = CreateCache(new HybridCacheOptions { DefaultLocalExpiration = localExpiration });
        var key = Faker.Random.AlphaNumeric(10);

        // when
        await cache.GetOrAddAsync(key, _ => new ValueTask<int?>(Faker.Random.Int()), l2Expiration, AbortToken);

        // then
        (await l1.GetExpirationAsync(key, AbortToken)).Should().BeLessThanOrEqualTo(localExpiration);
        (await l2.GetExpirationAsync(key, AbortToken)).Should().BeLessThanOrEqualTo(l2Expiration);
    }

    #endregion

    #region GetOrAddAsync - Stampede Protection

    [Fact]
    public async Task should_call_factory_only_once_when_concurrent_requests_for_same_key()
    {
        // given
        var (cache, _, _, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        var factoryCallCount = 0;
        var factoryGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // when - launch multiple concurrent requests; the factory stays parked until every caller has joined
        var tasks = Enumerable
            .Range(0, 10)
            .Select(_ =>
                cache
                    .GetOrAddAsync(
                        key,
                        async ct =>
                        {
                            Interlocked.Increment(ref factoryCallCount);
                            await factoryGate.Task.WaitAsync(ct);
                            return value;
                        },
                        TimeSpan.FromMinutes(5),
                        AbortToken
                    )
                    .AsTask()
            )
            .ToArray();

        factoryGate.SetResult();
        var results = await Task.WhenAll(tasks);

        // then
        factoryCallCount.Should().Be(1, "factory should only be called once due to stampede protection");
        results
            .Should()
            .AllSatisfy(r =>
            {
                r.HasValue.Should().BeTrue();
                r.Value.Should().Be(value);
            });
    }

    [Fact]
    public async Task should_double_check_l1_and_l2_after_acquiring_lock()
    {
        // given
        var (cache, _, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var l2Value = Faker.Random.Int();
        var factoryCalled = false;
        await l2.UpsertAsync(key, l2Value, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.GetOrAddAsync(
            key,
            _ =>
            {
                factoryCalled = true;
                return new ValueTask<int?>(999);
            },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(l2Value, "should return L2 value, not factory value");
        factoryCalled.Should().BeFalse("factory should not be called because L2 had the value");
    }

    #endregion

    #region RemoveAsync / RemoveByPrefixAsync / FlushAsync

    [Fact]
    public async Task should_remove_from_both_caches_and_publish_invalidation()
    {
        // given
        var (cache, l1, l2, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        await l1.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);
        await l2.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var removed = await cache.RemoveAsync(key, AbortToken);

        // then
        removed.Should().BeTrue();
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_publish_invalidation_when_key_does_not_exist()
    {
        // given
        var (cache, _, _, publisher) = CreateCache();

        // when
        var removed = await cache.RemoveAsync(Faker.Random.AlphaNumeric(10), AbortToken);

        // then
        removed.Should().BeFalse();
        await publisher.DidNotReceive().PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_remove_by_prefix_from_both_caches_and_publish()
    {
        // given
        var (cache, l1, l2, publisher) = CreateCache();
        const string prefix = "test:";
        await l1.UpsertAsync($"{prefix}key1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await l1.UpsertAsync($"{prefix}key2", 2, TimeSpan.FromMinutes(5), AbortToken);
        await l2.UpsertAsync($"{prefix}key1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await l2.UpsertAsync($"{prefix}key2", 2, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var removed = await cache.RemoveByPrefixAsync(prefix, AbortToken);

        // then
        removed.Should().Be(2);
        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Prefix == prefix), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_flush_both_caches_and_publish_flush_all()
    {
        // given
        var (cache, l1, l2, publisher) = CreateCache();
        await l1.UpsertAsync("key1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await l2.UpsertAsync("key2", 2, TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.FlushAsync(AbortToken);

        // then
        (await l1.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
        (await l2.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.FlushAll), Arg.Any<CancellationToken>());
    }

    #endregion

    #region Invalidation Handler

    [Theory]
    [InlineData("instance-2", false, 1L)]
    [InlineData("instance-1", true, 0L)]
    public async Task should_handle_received_key_invalidation_by_origin(
        string senderInstanceId,
        bool expectL1Retained,
        long expectedInvalidateCalls
    )
    {
        // given
        var (cache, l1, _, _) = CreateCache(new HybridCacheOptions { InstanceId = "instance-1" });
        var key = Faker.Random.AlphaNumeric(10);
        await l1.UpsertAsync(key, 42, TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = senderInstanceId, Key = key },
            AbortToken
        );

        // then
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().Be(expectL1Retained);
        cache.InvalidateCacheCalls.Should().Be(expectedInvalidateCalls);
    }

    [Fact]
    public async Task should_flush_l1_when_receiving_flush_all_invalidation()
    {
        // given
        var (cache, l1, _, _) = CreateCache(new HybridCacheOptions { InstanceId = "instance-1" });
        await l1.UpsertAsync("key1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await l1.UpsertAsync("key2", 2, TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = "instance-2", FlushAll = true },
            AbortToken
        );

        // then
        (await l1.GetCountAsync(cancellationToken: AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_remove_by_prefix_when_receiving_prefix_invalidation()
    {
        // given
        var (cache, l1, _, _) = CreateCache(new HybridCacheOptions { InstanceId = "instance-1" });
        const string prefix = "user:";
        await l1.UpsertAsync($"{prefix}1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await l1.UpsertAsync($"{prefix}2", 2, TimeSpan.FromMinutes(5), AbortToken);
        await l1.UpsertAsync("other:1", 3, TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = "instance-2", Prefix = prefix },
            AbortToken
        );

        // then
        (await l1.GetAsync<int>($"{prefix}1", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>($"{prefix}2", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>("other:1", AbortToken))
            .HasValue.Should()
            .BeTrue("keys without prefix should not be removed");
    }

    [Fact]
    public async Task should_remove_multiple_keys_when_receiving_keys_invalidation()
    {
        // given
        var (cache, l1, _, _) = CreateCache(new HybridCacheOptions { InstanceId = "instance-1" });
        await l1.UpsertAsync("key1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await l1.UpsertAsync("key2", 2, TimeSpan.FromMinutes(5), AbortToken);
        await l1.UpsertAsync("key3", 3, TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = "instance-2", Keys = ["key1", "key2"] },
            AbortToken
        );

        // then
        (await l1.GetAsync<int>("key1", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>("key2", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>("key3", AbortToken)).HasValue.Should().BeTrue("key3 was not in the invalidation list");
    }

    #endregion

    #region Exception Handling

    [Fact]
    public async Task should_still_populate_l1_when_l2_write_fails()
    {
        // given
        var (cache, l1, l2, _) = CreateTogglableCache();
        l2.FailWrites = true;
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when
        var result = await cache.GetOrAddAsync(
            key,
            _ => new ValueTask<int?>(value),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.HasValue.Should().BeTrue();
        result.Value.Should().Be(value);

        var l1Result = await l1.GetAsync<int>(key, AbortToken);
        l1Result.HasValue.Should().BeTrue();
        l1Result.Value.Should().Be(value);
    }

    [Fact]
    public async Task should_not_throw_when_publish_invalidation_fails()
    {
        // given
        var (cache, l1, l2, _) = CreateCache(backplane: CreateFaultingBackplane());
        var key = Faker.Random.AlphaNumeric(10);
        await l1.UpsertAsync(key, 42, TimeSpan.FromMinutes(5), AbortToken);
        await l2.UpsertAsync(key, 42, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var act = async () => await cache.RemoveAsync(key, AbortToken);

        // then
        await act.Should().NotThrowAsync();
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    #endregion

    #region Set Operations

    [Fact]
    public async Task should_serve_set_from_l2_without_seeding_l1_when_l1_misses()
    {
        // given - a set that exists only in L2 (written by another node)
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await l2.SetAddAsync<string>(key, ["a", "b", "c"], TimeSpan.FromMinutes(5), AbortToken);

        // when - two consecutive hybrid reads (the second used to throw InvalidCastException)
        var first = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        var second = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        // then - both reads serve the L2 members and L1 holds no entry for the key
        first.HasValue.Should().BeTrue();
        first.Value.Should().BeEquivalentTo("a", "b", "c");
        second.HasValue.Should().BeTrue();
        second.Value.Should().BeEquivalentTo("a", "b", "c");
        (await l1.ExistsAsync(key, AbortToken)).Should().BeFalse("cold set reads must not seed L1");
    }

    [Fact]
    public async Task should_return_every_member_when_this_node_adds_to_a_set_another_node_wrote()
    {
        // given
        var (cache, _, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await l2.SetAddAsync<string>(key, ["a", "b"], TimeSpan.FromMinutes(5), AbortToken);

        // when
        await cache.SetAddAsync<string>(key, ["c"], TimeSpan.FromMinutes(5), AbortToken);

        // then
        var all = await cache.GetAllSetMembersAsync<string>(key, AbortToken);
        var page = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        all.Value.Should().BeEquivalentTo("a", "b", "c");
        page.Value.Should().BeEquivalentTo("a", "b", "c");
    }

    [Fact]
    public async Task should_read_the_set_from_l2_when_l1_still_holds_a_plain_value()
    {
        // given - another node replaced a plain value with a set, and its invalidation has not arrived yet
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await l1.UpsertAsync(key, "stale", TimeSpan.FromMinutes(5), AbortToken);
        await l2.SetAddAsync<string>(key, ["a", "b"], TimeSpan.FromMinutes(5), AbortToken);

        // when
        var all = await cache.GetAllSetMembersAsync<string>(key, AbortToken);
        var page = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);

        // then
        all.Value.Should().BeEquivalentTo("a", "b");
        page.Value.Should().BeEquivalentTo("a", "b");
    }

    [Theory]
    [InlineData("set-add", "c", 1)]
    [InlineData("set-remove", "a", 1)]
    [InlineData("set-remove", "missing", 0)]
    public async Task should_drop_l1_when_a_set_mutation_succeeds(string operation, string member, long expected)
    {
        // given - the same late invalidation, so this node's plain value is stale
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await l1.UpsertAsync(key, "stale", TimeSpan.FromMinutes(5), AbortToken);
        await l2.SetAddAsync<string>(key, ["a", "b"], TimeSpan.FromMinutes(5), AbortToken);

        // when
        var changed = operation switch
        {
            "set-add" => await cache.SetAddAsync<string>(key, [member], TimeSpan.FromMinutes(5), AbortToken),
            "set-remove" => await cache.SetRemoveAsync<string>(key, [member], TimeSpan.FromMinutes(5), AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

        // then
        changed.Should().Be(expected);
        (await l1.ExistsAsync(key, AbortToken)).Should().BeFalse("sets live only in L2");
    }

    #endregion

    #region UpsertAsync / TryInsertAsync / Numeric / Dispose

    [Fact]
    public async Task should_upsert_to_both_caches_and_publish_invalidation()
    {
        // given
        var (cache, l1, l2, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when
        var result = await cache.UpsertAsync(key, value, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().BeTrue();
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-300)]
    public async Task should_evict_from_an_l2_that_is_not_an_entry_store_when_the_duration_is_not_positive(int seconds)
    {
        // given — an L2 with only the ICache contract, which rejects a negative expiration
        using var store = new InMemoryCache(FakeTime, new InMemoryCacheOptions());
        var l2 = Substitute.For<IRemoteCache>();
        l2.UpsertAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
                store.UpsertAsync(
                    call.ArgAt<string>(0),
                    call.ArgAt<int>(1),
                    call.ArgAt<TimeSpan?>(2),
                    call.ArgAt<CancellationToken>(3)
                )
            );
        var cache = CreateHybridCache(CreateLocalCache(), l2);
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, 1, TimeSpan.FromMinutes(5), AbortToken);
        (await store.ExistsAsync(key, AbortToken)).Should().BeTrue();

        // when — the clock moves between stamping the entry and writing it to L2, as a real one does
        FakeTime.AutoAdvanceAmount = TimeSpan.FromMilliseconds(1);
        await cache.UpsertEntryAsync(
            key,
            2,
            new CacheEntryOptions { Duration = TimeSpan.FromSeconds(seconds) },
            AbortToken
        );

        // then
        (await store.ExistsAsync(key, AbortToken))
            .Should()
            .BeFalse("the old value must not outlive an expire-now write");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_publish_invalidation_only_when_try_insert_adds_the_key(bool keyAlreadyInL2)
    {
        // given
        var (cache, _, l2, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);

        if (keyAlreadyInL2)
        {
            await l2.UpsertAsync(key, 1, TimeSpan.FromMinutes(5), AbortToken);
        }

        // when
        var inserted = await cache.TryInsertAsync(key, 2, TimeSpan.FromMinutes(5), AbortToken);

        // then
        inserted.Should().Be(!keyAlreadyInL2);

        if (keyAlreadyInL2)
        {
            await publisher
                .DidNotReceive()
                .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>());
        }
        else
        {
            await publisher
                .Received(1)
                .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task should_serve_a_zero_total_after_an_increment_reaches_zero()
    {
        // given - a decrement that brings the running total back to exactly 0 still reads 0, not a miss
        var (cache, _, _, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        await cache.IncrementAsync(key, 5L, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.IncrementAsync(key, -5L, TimeSpan.FromMinutes(5), AbortToken);

        // then
        result.Should().Be(0L);
        var read = await cache.GetAsync<long>(key, AbortToken);
        read.HasValue.Should().BeTrue("a 0 total is a valid stored value, not a no-op signal");
        read.Value.Should().Be(0L);
    }

    [Fact]
    public async Task should_throw_when_used_after_dispose()
    {
        // given
        var (cache, _, _, _) = CreateCache();
        await cache.DisposeAsync();

        // when
        var act = async () => await cache.GetAsync<int>("key", AbortToken);

        // then
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task should_handle_double_dispose_safely()
    {
        // given
        var (cache, _, _, _) = CreateCache();

        // when
        var act = async () =>
        {
            await cache.DisposeAsync();
            await cache.DisposeAsync();
        };

        // then
        await act.Should().NotThrowAsync();
    }

    #endregion

    #region Cancellation Token Propagation

    [Fact]
    public async Task should_cancel_factory_token_when_caller_token_is_cancelled()
    {
        // given — the coordinator hands the factory a detached token linked to caller cancellation
        var (cache, _, _, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        using var cts = new CancellationTokenSource();
        var receivedToken = CancellationToken.None;
        var factoryReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // when — cancel the caller token while the factory is in flight
        var act = async () =>
            await cache.GetOrAddAsync(
                key,
                async ct =>
                {
                    receivedToken = ct;
                    factoryReached.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return 42;
                },
                TimeSpan.FromMinutes(5),
                cts.Token
            );

        var assertion = act.Should().ThrowAsync<OperationCanceledException>();
        await factoryReached.Task.Bounded();
        await cts.CancelAsync();
        await assertion;

        // then — the factory observed a cancellable token that fired on caller cancellation
        receivedToken.CanBeCanceled.Should().BeTrue();
        receivedToken.IsCancellationRequested.Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_throw_when_cancellation_requested_before_or_during_factory(bool cancelBefore)
    {
        // given
        var (cache, _, _, _) = CreateCache();
        using var cts = new CancellationTokenSource();

        if (cancelBefore)
        {
            await cts.CancelAsync();
        }

        // when
        var act = async () =>
            await cache.GetOrAddAsync(
                "key",
                async ct =>
                {
                    if (!cancelBefore)
                    {
                        await cts.CancelAsync();
                        ct.ThrowIfCancellationRequested();
                    }

                    return 42;
                },
                TimeSpan.FromMinutes(5),
                cts.Token
            );

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    #endregion

    #region Factory Write Backplane Publication

    [Fact]
    public async Task should_publish_key_invalidation_when_cold_miss_factory_writes()
    {
        // given
        var (cache, _, _, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when
        var result = await cache.GetOrAddAsync(
            key,
            _ => new ValueTask<int?>(value),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        result.Value.Should().Be(value);
        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Key == key && m.InstanceId != null),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_publish_key_invalidation_when_soft_timeout_background_completion_writes()
    {
        // given — a stale reserve exists so the slow factory soft-times-out and completes in the background
        var (cache, _, _, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(1),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromHours(1),
            FailSafeThrottleDuration = TimeSpan.FromSeconds(30),
            FactorySoftTimeout = TimeSpan.FromMilliseconds(75),
            BackgroundFactoryCeiling = TimeSpan.FromSeconds(5),
        };

        await cache.GetOrAddAsync(key, _ => new ValueTask<int?>(1), options, AbortToken);
        FakeTime.Advance(options.Duration + TimeSpan.FromMilliseconds(50));
        publisher.ClearReceivedCalls();

        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = _SignalOnPublish(publisher);
        var softTimerArmed = FakeTime.WatchForTimer(options.FactorySoftTimeout);

        // when — the caller soft-times-out, then the detached factory completes and writes through the store
        var timedOutTask = cache
            .GetOrAddAsync(key, _GatedFactory(factoryStarted, factoryGate), options, AbortToken)
            .AsTask();
        await factoryStarted.Task.Bounded();
        await softTimerArmed.Bounded();
        FakeTime.Advance(options.FactorySoftTimeout);
        var timedOut = await timedOutTask.Bounded();
        factoryGate.SetResult(2);
        await published.Bounded();

        // then
        timedOut.Value.Should().Be(1);
        timedOut.IsStale.Should().BeTrue();
        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_publish_key_invalidation_when_eager_refresh_writes()
    {
        // given
        var (cache, _, _, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(10), EagerRefreshThreshold = 0.5f };

        await cache.GetOrAddAsync(key, _ => new ValueTask<int?>(1), options, AbortToken);
        publisher.ClearReceivedCalls();
        var published = _SignalOnPublish(publisher);
        FakeTime.Advance(TimeSpan.FromMinutes(6));

        // when — the fresh hit triggers a background eager refresh that writes the new value
        var hit = await cache.GetOrAddAsync(key, _ => new ValueTask<int?>(2), options, AbortToken);
        await published.Bounded();

        // then — exactly one publish: the eager value write broadcasts, the eager gate restamp does not
        hit.Value.Should().Be(1);
        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_publish_when_conditional_factory_reports_not_modified()
    {
        // given — a logically-expired but physically-present entry written by a conditional factory
        var (cache, _, _, publisher) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int(1, 100);
        var options = CreateFailSafeOptions();

        await cache.GetOrAddAsync<int>(
            key,
            (context, _) => new ValueTask<CacheFactoryResult<int>>(context.Modified(value)),
            options,
            AbortToken
        );

        FakeTime.Advance(options.Duration + TimeSpan.FromSeconds(1));
        publisher.ClearReceivedCalls();

        // when — the conditional factory extends the existing value in place (HTTP-304 pattern)
        var result = await cache.GetOrAddAsync<int>(
            key,
            (context, _) => new ValueTask<CacheFactoryResult<int>>(context.NotModified()),
            options,
            AbortToken
        );

        // then — peers' bytes are still identical, so no invalidation is broadcast for the restamp
        result.Value.Should().Be(value);
        result.IsStale.Should().BeFalse("the NotModified restamp makes the entry fresh again");
        await publisher.DidNotReceive().PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_not_fail_caller_and_queue_publish_for_replay_when_factory_write_publish_fails()
    {
        // given — L2 healthy, the backplane down for the first publish, auto-recovery on
        var failPublish = true;
        var publisher = CreateToggleableBackplane(() => failPublish);
        var (cache, _, l2, _) = CreateCache(new HybridCacheOptions { EnableAutoRecovery = true }, publisher);
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();

        // when — the factory write succeeds but its invalidation publish fails
        var result = await cache.GetOrAddAsync(
            key,
            _ => new ValueTask<int?>(value),
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then — the caller is unaffected, both tiers hold the value, and the publish is queued for replay
        result.Value.Should().Be(value);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        cache.RecoveryQueue!.Count.Should().Be(1);

        // when — the backplane recovers and the cadence elapses
        failPublish = false;
        FakeTime.Advance(TimeSpan.FromSeconds(5));
        await cache.RecoveryQueue.ProcessAsync(AbortToken);

        // then — the captured invalidation was re-published
        cache.RecoveryQueue.Count.Should().Be(0);
        await publisher
            .Received(2)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_drop_peer_l1_entry_when_factory_write_invalidation_received()
    {
        // given — two nodes share an L2; the peer's L1 holds an outdated copy of the key
        var sharedL2 = CreateRemoteAdapter();
        var published = new List<CacheInvalidationMessage>();
        var publisherA = Substitute.For<IHybridCacheBackplane>();
        publisherA
            .PublishAsync(Arg.Do<CacheInvalidationMessage>(published.Add), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);

        var l1A = CreateLocalCache();
        var l1B = CreateLocalCache();
        var nodeA = CreateHybridCache(l1A, sharedL2, new HybridCacheOptions { InstanceId = "node-a" }, publisherA);
        var nodeB = CreateHybridCache(l1B, sharedL2, new HybridCacheOptions { InstanceId = "node-b" });

        var key = Faker.Random.AlphaNumeric(10);
        await l1B.UpsertAsync(key, 1, TimeSpan.FromMinutes(5), AbortToken);

        // when — node A's factory write publishes, and node B receives the invalidation
        var fresh = await nodeA.GetOrAddAsync(key, _ => new ValueTask<int?>(2), TimeSpan.FromMinutes(5), AbortToken);
        published.Should().ContainSingle(m => m.Key == key && m.InstanceId == "node-a");
        await nodeB.HandleInvalidationAsync(
            published.Single(m => string.Equals(m.Key, key, StringComparison.Ordinal)),
            AbortToken
        );

        // then — node B dropped its outdated L1 copy and the next read converges through the shared L2
        fresh.Value.Should().Be(2);
        (await l1B.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        (await nodeB.GetAsync<int>(key, AbortToken)).Value.Should().Be(2);
    }

    [Fact]
    public async Task should_ignore_self_originated_factory_write_invalidation()
    {
        // given — a node that captures its own factory-write invalidation
        var published = new List<CacheInvalidationMessage>();
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Do<CacheInvalidationMessage>(published.Add), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);

        var (cache, l1, _, _) = CreateCache(new HybridCacheOptions { InstanceId = "instance-1" }, publisher);
        var key = Faker.Random.AlphaNumeric(10);
        var value = Faker.Random.Int();
        await cache.GetOrAddAsync(key, _ => new ValueTask<int?>(value), TimeSpan.FromMinutes(5), AbortToken);
        published.Should().ContainSingle(m => m.Key == key);

        // when — the message echoes back to its own originator
        await cache.HandleInvalidationAsync(published.Single(), AbortToken);

        // then — the self-originated message is filtered and the freshly-written L1 entry survives
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(value);
        cache.InvalidateCacheCalls.Should().Be(0);
    }

    #endregion

    #region L2 Disruption Mid-Factory & Breaker-Only Consistency

    [Fact]
    public async Task should_win_with_factory_value_when_l2_entry_removed_mid_factory()
    {
        // given — a factory in flight while another actor writes and then removes the L2 entry
        var (cache, l1, l2, _) = CreateCache();
        var key = Faker.Random.AlphaNumeric(10);
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = cache
            .GetOrAddAsync(key, _GatedFactory(factoryStarted, factoryGate), TimeSpan.FromMinutes(5), AbortToken)
            .AsTask();
        await factoryStarted.Task.Bounded();

        // when
        await l2.UpsertAsync(key, 99, TimeSpan.FromMinutes(5), AbortToken);
        await l2.RemoveAsync(key, AbortToken);
        factoryGate.SetResult(42);
        var result = await pending;

        // then — the factory result wins and both tiers converge on it (no torn state)
        result.Value.Should().Be(42);
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
    }

    [Fact]
    public async Task should_return_factory_value_and_keep_l1_when_l2_starts_failing_mid_factory()
    {
        // given — L2 healthy at read time, failing by the time the factory write lands
        var (cache, l1, l2, publisher) = CreateTogglableCache();
        var key = Faker.Random.AlphaNumeric(10);
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = cache
            .GetOrAddAsync(key, _GatedFactory(factoryStarted, factoryGate), TimeSpan.FromMinutes(5), AbortToken)
            .AsTask();
        await factoryStarted.Task.Bounded();

        // when
        l2.FailWrites = true;
        factoryGate.SetResult(42);
        var result = await pending;

        // then — caller still gets the factory value, L1 holds it, failed L2 write is swallowed, invalidation broadcasts
        result.Value.Should().Be(42);
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
        (await l2.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse("the L2 write failed and was swallowed");
        await publisher
            .Received(1)
            .PublishAsync(Arg.Is<CacheInvalidationMessage>(m => m.Key == key), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("try-replace-if-equal")]
    [InlineData("increment")]
    [InlineData("set-add")]
    [InlineData("set-remove")]
    [InlineData("remove-by-prefix")]
    public async Task should_wipe_l1_when_l2_mutation_fails_in_breaker_only_mode(string operation)
    {
        // given — circuit breaker on, auto-recovery off (RecoveryQueue null); failed L2 mutations have an unknown
        // outcome, so L1 must be wiped before rethrowing so this node does not serve stale data.
        var (cache, l1, l2, _) = CreateTogglableCache(
            new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30) }
        );
        var prefix = Faker.Random.AlphaNumeric(10) + ":";
        var key = prefix + "1";

        switch (operation)
        {
            case "increment":
                await cache.IncrementAsync(key, 7L, TimeSpan.FromMinutes(5), AbortToken);
                (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(7L);
                (await l1.GetAsync<long>(key, AbortToken)).HasValue.Should().BeTrue();
                break;
            default:
                await cache.UpsertAsync(key, 7, TimeSpan.FromMinutes(5), AbortToken);
                (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeTrue();
                break;
        }

        // when — L2 mutation fails
        l2.FailWrites = true;
        Func<Task> act = operation switch
        {
            "remove" => async () => await cache.RemoveAsync(key, AbortToken),
            "try-replace-if-equal" => async () =>
                await cache.TryReplaceIfEqualAsync(key, 7, 8, TimeSpan.FromMinutes(5), AbortToken),
            "increment" => async () => await cache.IncrementAsync(key, 1L, TimeSpan.FromMinutes(5), AbortToken),
            "set-add" => async () => await cache.SetAddAsync<string>(key, ["c"], TimeSpan.FromMinutes(5), AbortToken),
            "set-remove" => async () =>
                await cache.SetRemoveAsync<string>(key, ["a"], TimeSpan.FromMinutes(5), AbortToken),
            "remove-by-prefix" => async () => await cache.RemoveByPrefixAsync(prefix, AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

        // then — failure surfaces and L1 is wiped
        await act.Should().ThrowAsync<InvalidOperationException>();

        var l1StillHasValue = operation switch
        {
            "increment" => (await l1.GetAsync<long>(key, AbortToken)).HasValue,
            _ => (await l1.GetAsync<int>(key, AbortToken)).HasValue,
        };
        l1StillHasValue.Should().BeFalse("L1 must be wiped before the L2 failure is rethrown");
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("expire")]
    [InlineData("upsert")]
    [InlineData("upsert-all")]
    [InlineData("try-replace")]
    [InlineData("try-replace-if-equal")]
    [InlineData("increment")]
    [InlineData("set-if-higher")]
    [InlineData("set-if-lower")]
    [InlineData("set-add")]
    [InlineData("set-remove")]
    [InlineData("remove-if-equal")]
    public async Task should_wipe_l1_when_l2_mutation_fails_under_default_options(string operation)
    {
        // given — default options (circuit breaker off, auto-recovery off); L2 mutation throws an unknown-outcome error
        var (cache, l1, l2, publisher) = CreateTogglableCache(new HybridCacheOptions());
        var key = Faker.Random.AlphaNumeric(10);
        var otherKey = Faker.Random.AlphaNumeric(10);
        var ttl = TimeSpan.FromMinutes(5);

        switch (operation)
        {
            case "increment":
            case "set-if-higher":
            case "set-if-lower":
                await cache.IncrementAsync(key, 7L, ttl, AbortToken);
                _ = await cache.GetAsync<long>(key, AbortToken);
                (await l1.GetAsync<long>(key, AbortToken)).HasValue.Should().BeTrue();
                break;
            case "expire":
                await cache.UpsertEntryAsync(
                    key,
                    7,
                    new CacheEntryOptions
                    {
                        Duration = TimeSpan.FromMinutes(1),
                        IsFailSafeEnabled = true,
                        FailSafeMaxDuration = TimeSpan.FromMinutes(5),
                    },
                    AbortToken
                );
                (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeTrue();
                break;
            case "upsert-all":
                await cache.UpsertAsync(key, 7, ttl, AbortToken);
                await cache.UpsertAsync(otherKey, 8, ttl, AbortToken);
                break;
            default:
                await cache.UpsertAsync(key, 7, ttl, AbortToken);
                (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeTrue();
                break;
        }

        publisher.ClearReceivedCalls();

        // when — L2 throws
        l2.FailWrites = true;
        Func<Task> act = operation switch
        {
            "remove" => async () => await cache.RemoveAsync(key, AbortToken),
            "expire" => async () => await cache.ExpireAsync(key, AbortToken),
            "upsert" => async () => await cache.UpsertAsync(key, 9, ttl, AbortToken),
            "upsert-all" => async () =>
                await cache.UpsertAllAsync(
                    new Dictionary<string, int>(StringComparer.Ordinal) { [key] = 9, [otherKey] = 10 },
                    ttl,
                    AbortToken
                ),
            "try-replace" => async () => await cache.TryReplaceAsync(key, 9, ttl, AbortToken),
            "try-replace-if-equal" => async () => await cache.TryReplaceIfEqualAsync(key, 7, 9, ttl, AbortToken),
            "increment" => async () => await cache.IncrementAsync(key, 1L, ttl, AbortToken),
            "set-if-higher" => async () => await cache.SetIfHigherAsync(key, 10L, ttl, AbortToken),
            "set-if-lower" => async () => await cache.SetIfLowerAsync(key, 2L, ttl, AbortToken),
            "set-add" => async () => await cache.SetAddAsync<string>(key, ["c"], ttl, AbortToken),
            "set-remove" => async () => await cache.SetRemoveAsync<string>(key, ["a"], ttl, AbortToken),
            "remove-if-equal" => async () => await cache.RemoveIfEqualAsync(key, 7, AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

        // then — failure propagates and L1 no longer serves the pre-mutation value
        await act.Should().ThrowAsync<InvalidOperationException>();

        if (operation is "increment" or "set-if-higher" or "set-if-lower")
        {
            (await l1.GetAsync<long>(key, AbortToken)).HasValue.Should().BeFalse();
        }
        else if (string.Equals(operation, "expire", StringComparison.Ordinal))
        {
            (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
            var reserve = await ((IFactoryCacheStore)l1).TryGetEntryAsync<int>(key, cancellationToken: AbortToken);
            reserve.Found.Should().BeTrue("ExpireAsync preserves the fail-safe reserve in L1");
        }
        else if (string.Equals(operation, "upsert-all", StringComparison.Ordinal))
        {
            (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
            (await l1.GetAsync<int>(otherKey, AbortToken)).HasValue.Should().BeFalse();
            await publisher
                .Received(1)
                .PublishAsync(
                    Arg.Is<CacheInvalidationMessage>(m => m.Keys != null && m.Keys.Contains(key)),
                    Arg.Any<CancellationToken>()
                );
        }
        else
        {
            (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_resurrect_key_when_factory_write_lands_after_concurrent_removal(bool viaInvalidation)
    {
        // given — a removal or foreign invalidation interleaves with an in-flight factory
        var (cache, l1, l2, _) = CreateCache(new HybridCacheOptions { InstanceId = "instance-1" });
        var key = Faker.Random.AlphaNumeric(10);
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryGate = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = cache
            .GetOrAddAsync(key, _GatedFactory(factoryStarted, factoryGate), TimeSpan.FromMinutes(5), AbortToken)
            .AsTask();
        await factoryStarted.Task.Bounded();

        // when
        if (viaInvalidation)
        {
            await cache.HandleInvalidationAsync(
                new CacheInvalidationMessage
                {
                    InstanceId = "instance-2",
                    Key = key,
                    Timestamp = FakeTime.GetUtcNow(),
                },
                AbortToken
            );
        }
        else
        {
            await cache.RemoveAsync(key, AbortToken);
        }

        factoryGate.SetResult(42);
        var result = await pending;

        // then — PINNED: the late factory write wins and resurrects the key in both tiers
        result.Value.Should().Be(42);

        if (viaInvalidation)
        {
            cache.InvalidateCacheCalls.Should().Be(1);
        }

        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
        (await l2.GetAsync<int>(key, AbortToken)).Value.Should().Be(42);
    }

    #endregion

    #region Batch Operations Under Partial L2 Failure

    [Fact]
    public async Task should_return_partial_count_clear_l1_members_and_publish_all_keys_when_upsert_all_partially_succeeds()
    {
        // given — L2 reports a partial batch write (2 of 3 members landed)
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.UpsertAllAsync(Arg.Any<IDictionary<string, int>>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(2);
        var publisher = CreateNoopBackplane();
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { EnableAutoRecovery = true }, publisher);

        var values = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["batch-key-1"] = 1,
            ["batch-key-2"] = 2,
            ["batch-key-3"] = 3,
        };

        foreach (var (key, value) in values)
        {
            await l1.UpsertAsync(key, value + 100, TimeSpan.FromMinutes(5), AbortToken);
        }

        // when
        var setCount = await cache.UpsertAllAsync(values, TimeSpan.FromMinutes(5), AbortToken);

        // then — L2 count returned as-is; all members cleared from L1; invalidation published; nothing queued
        setCount.Should().Be(2);

        foreach (var key in values.Keys)
        {
            (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse("partial batch failure clears L1");
        }

        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Keys != null && m.Keys.Length == 3),
                Arg.Any<CancellationToken>()
            );
        cache.RecoveryQueue!.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_clear_l1_and_publish_all_keys_when_try_insert_all_partially_succeeds()
    {
        // given — L2 reports 1 of 2 keys inserted
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.TryInsertAllAsync(Arg.Any<IDictionary<string, int>>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(1);
        var publisher = CreateNoopBackplane();
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions(), publisher);

        var values = new Dictionary<string, int>(StringComparer.Ordinal) { ["k1"] = 1, ["k2"] = 2 };
        await l1.UpsertAsync("k1", 100, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var inserted = await cache.TryInsertAllAsync(values, TimeSpan.FromMinutes(5), AbortToken);

        // then — L1 cleared so neither rejected nor stale values are served; invalidation published
        inserted.Should().Be(1);
        (await l1.GetAsync<int>("k1", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>("k2", AbortToken)).HasValue.Should().BeFalse();
        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(m => m.Keys != null && m.Keys.Length == 2),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_not_touch_l1_or_publish_when_try_insert_all_inserts_nothing()
    {
        // given — L2 reports 0 keys inserted
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.TryInsertAllAsync(Arg.Any<IDictionary<string, int>>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(0);
        var publisher = CreateNoopBackplane();
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions(), publisher);

        await l1.UpsertAsync("k1", 100, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var inserted = await cache.TryInsertAllAsync(
            new Dictionary<string, int>(StringComparer.Ordinal) { ["k1"] = 1, ["k2"] = 2 },
            TimeSpan.FromMinutes(5),
            AbortToken
        );

        // then
        inserted.Should().Be(0);
        (await l1.GetAsync<int>("k1", AbortToken)).Value.Should().Be(100);
        (await l1.GetAsync<int>("k2", AbortToken)).HasValue.Should().BeFalse();
        await publisher.DidNotReceiveWithAnyArgs().PublishAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_return_zero_and_open_circuit_when_try_insert_all_l2_fails()
    {
        // given — circuit breaker enabled and L2 throws
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.TryInsertAllAsync(Arg.Any<IDictionary<string, int>>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<int>>(_ => throw new InvalidOperationException("l2 down"));
        var publisher = CreateNoopBackplane();
        var cache = CreateHybridCache(
            l1,
            l2,
            new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30) },
            publisher
        );

        var values = new Dictionary<string, int>(StringComparer.Ordinal) { ["k1"] = 1 };

        // when — first call opens circuit; second call short-circuits without hitting L2
        var first = await cache.TryInsertAllAsync(values, TimeSpan.FromMinutes(5), AbortToken);
        var second = await cache.TryInsertAllAsync(values, TimeSpan.FromMinutes(5), AbortToken);

        // then
        first.Should().Be(0);
        second.Should().Be(0);
        await l2.Received(1)
            .TryInsertAllAsync(Arg.Any<IDictionary<string, int>>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_propagate_exception_clear_l1_and_notify_peers_when_remove_all_l2_fails_mid_batch()
    {
        // given — the L2 bulk removal throws
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new InvalidOperationException("L2 batch failed"));
        var publisher = CreateNoopBackplane();
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { EnableAutoRecovery = true }, publisher);

        string[] keys = ["bulk-remove-1", "bulk-remove-2"];

        foreach (var key in keys)
        {
            await l1.UpsertAsync(key, 1, TimeSpan.FromMinutes(5), AbortToken);
        }

        // when
        var act = async () => await cache.RemoveAllAsync(keys, AbortToken);

        // then — failure propagates, L1 is cleaned before rethrow, nothing queued
        await act.Should().ThrowAsync<InvalidOperationException>();

        foreach (var key in keys)
        {
            (await l1.GetAsync<int>(key, AbortToken))
                .HasValue.Should()
                .BeFalse("L1 is cleaned before the rethrow to avoid stale entries");
        }

        // L2 may have removed some keys before it failed, so the peers drop their copies of all of them
        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(message => message.Keys!.SequenceEqual(keys)),
                Arg.Any<CancellationToken>()
            );
        cache.RecoveryQueue!.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task should_surface_the_l2_failure_when_a_bulk_removal_also_cannot_notify_peers(
        bool byPrefix,
        bool callerCancels
    )
    {
        // given — the L2 bulk removal throws, then the caller leaves during the publish, or the backplane is down
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new InvalidOperationException("L2 batch failed"));
        l2.RemoveByPrefixAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new InvalidOperationException("L2 batch failed"));
        var delivered = new List<CacheInvalidationMessage>();
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (!callerCancels)
                {
                    throw new InvalidOperationException("backplane down");
                }

                caller.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                delivered.Add(call.Arg<CacheInvalidationMessage>());

                return ValueTask.CompletedTask;
            });
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { ReThrowBackplaneExceptions = true }, publisher);
        await l1.UpsertAsync("bulk-remove", 1, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var act = async () =>
            byPrefix
                ? await cache.RemoveByPrefixAsync("bulk-", caller.Token)
                : await cache.RemoveAllAsync(["bulk-remove"], caller.Token);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("L2 batch failed");
        (await l1.GetAsync<int>("bulk-remove", AbortToken)).HasValue.Should().BeFalse();
        if (callerCancels)
        {
            var message = delivered.Should().ContainSingle().Which;
            message.Prefix.Should().Be(byPrefix ? "bulk-" : null);
            (message.Keys ?? []).Should().Equal(byPrefix ? [] : ["bulk-remove"]);
        }

        await publisher.Received(1).PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_clear_l1_and_notify_peers_when_remove_by_prefix_l2_fails_midway(bool resilienceConfigured)
    {
        // given: L2 fails partway through the sweep, with and without a circuit breaker and auto-recovery
        var options = resilienceConfigured
            ? new HybridCacheOptions
            {
                EnableAutoRecovery = true,
                DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30),
            }
            : new HybridCacheOptions();
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.RemoveByPrefixAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<int>(_ => throw new InvalidOperationException("L2 sweep failed"));
        var publisher = CreateNoopBackplane();
        var cache = CreateHybridCache(l1, l2, options, publisher);
        await l1.UpsertAsync("orders:1", 1, TimeSpan.FromMinutes(5), AbortToken);
        await l1.UpsertAsync("customers:1", 1, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var act = async () => await cache.RemoveByPrefixAsync("orders:", AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("L2 sweep failed");
        (await l1.GetAsync<int>("orders:1", AbortToken)).HasValue.Should().BeFalse();
        (await l1.GetAsync<int>("customers:1", AbortToken)).HasValue.Should().BeTrue();

        // L2 may have removed some keys before it failed, so the peers drop their copies of all of them
        await publisher
            .Received(1)
            .PublishAsync(
                Arg.Is<CacheInvalidationMessage>(message => message.Prefix == "orders:"),
                Arg.Any<CancellationToken>()
            );
        (cache.RecoveryQueue?.Count ?? 0).Should().Be(0);

        // An open circuit skips L2 on the next read
        l2.ClearReceivedCalls();
        (await cache.GetAsync<int>("orders:1", AbortToken)).HasValue.Should().BeFalse();
        l2.ReceivedCalls().Any().Should().Be(!resilienceConfigured);
    }

    [Fact]
    public async Task should_refuse_an_empty_prefix_before_any_tier_sees_it()
    {
        // given: the breaker would open if the refusal came from L2
        var l1 = CreateLocalCache();
        var l2 = CreateRemoteAdapter();
        var cache = CreateHybridCache(
            l1,
            l2,
            new HybridCacheOptions { DistributedCacheCircuitBreakerDuration = TimeSpan.FromSeconds(30) }
        );
        await l2.UpsertAsync("orders:1", 1, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var act = async () => await cache.RemoveByPrefixAsync("", AbortToken);

        // then: L2 still answers the next read
        await act.Should().ThrowAsync<ArgumentException>();
        (await cache.GetAsync<int>("orders:1", AbortToken)).Value.Should().Be(1);
    }

    [Fact]
    public async Task should_degrade_to_partial_l1_result_when_get_all_l2_read_fails_mid_batch()
    {
        // given — L1 holds one of the two requested keys; the L2 batch read for the misses throws
        var l1 = CreateLocalCache();
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetAllWithExpirationAsync<int>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns<IDictionary<string, CacheValueWithExpiration<int>>>(_ =>
                throw new InvalidOperationException("L2 read failed")
            );
        var cache = CreateHybridCache(l1, l2, new HybridCacheOptions { EnableAutoRecovery = true });

        await l1.UpsertAsync("batch-get-1", 1, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.GetAllAsync<int>(["batch-get-1", "batch-get-2"], AbortToken);

        // then
        result.Should().ContainKey("batch-get-1");
        result["batch-get-1"].HasValue.Should().BeTrue();
        result["batch-get-1"].Value.Should().Be(1);
        result.Should().ContainKey("batch-get-2");
        result["batch-get-2"].HasValue.Should().BeFalse("L2 failed before producing a value for this key");
        cache.RecoveryQueue!.Count.Should().Be(0);
    }

    [Fact]
    public async Task should_degrade_to_partial_l1_result_and_log_without_exception_when_get_all_l2_read_times_out()
    {
        // given — L1 holds one of two requested keys; the L2 batch read parks indefinitely so the soft timeout fires
        using var logs = new RecordingLoggerProvider();
        var (cache, l1, l2, _) = CreateGatedCache(
            new HybridCacheOptions
            {
                DistributedCacheSoftTimeout = TimeSpan.FromMilliseconds(50),
                DistributedCacheHardTimeout = TimeSpan.FromSeconds(5),
            },
            logger: logs.CreateLogger<HybridCache>(),
            timeProvider: TimeProvider.System
        );
        l2.ReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await l1.UpsertAsync("batch-get-1", 1, TimeSpan.FromMinutes(5), AbortToken);

        // when — the soft timeout fires while the L2 read is parked
        var task = cache.GetAllAsync<int>(["batch-get-1", "batch-get-2"], AbortToken).AsTask();
        await l2.ReadStarted.Task.Bounded();
        var result = await task.Bounded();

        // then — degraded to partial L1 result without throwing; status-log (EventId 22) fired, not exception (21)
        result.Should().ContainKey("batch-get-1");
        result["batch-get-1"].HasValue.Should().BeTrue();
        result["batch-get-1"].Value.Should().Be(1);
        result.Should().ContainKey("batch-get-2");
        result["batch-get-2"].HasValue.Should().BeFalse("L2 timed out before returning a value for this key");
        l2.ReadAttempts.Should().Be(1);
        logs.Entries.Should()
            .Contain(e => e.EventId.Id == 22, "the timeout/circuit-open arm logs without an exception");
        logs.Entries.Should().NotContain(e => e.EventId.Id == 21, "no exception arm should fire on a clean timeout");
    }

    #endregion

    #region Cancellation During L2 Phases

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_propagate_cancellation_without_recovery_when_caller_cancels_mid_l2(bool duringRead)
    {
        // given — the L2 read or write parks on a gate honoring the caller token
        var (cache, l1, l2, publisher) = CreateGatedCache(new HybridCacheOptions { EnableAutoRecovery = true });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        if (duringRead)
        {
            l2.ReadGate = gate;
        }
        else
        {
            l2.WriteGate = gate;
        }

        var key = Faker.Random.AlphaNumeric(10);
        var factoryCalls = 0;
        using var cts = new CancellationTokenSource();

        // when — the caller cancels while the gated L2 phase is in flight
        var pending = cache
            .GetOrAddAsync(
                key,
                _ =>
                {
                    factoryCalls++;
                    return new ValueTask<int?>(42);
                },
                TimeSpan.FromMinutes(5),
                cts.Token
            )
            .AsTask();

        await (duringRead ? l2.ReadStarted : l2.WriteStarted).Task.Bounded();
        await cts.CancelAsync();
        var act = async () => await pending;

        // then — caller cancellation propagates and is never misclassified into recovery
        await act.Should().ThrowAsync<OperationCanceledException>();
        cache.RecoveryQueue!.Count.Should().Be(0, "caller cancellation must not be queued for recovery");

        if (duringRead)
        {
            factoryCalls.Should().Be(0, "a cancelled L2 read must not degrade to a miss that runs the factory");
        }
        else
        {
            (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
            await publisher
                .DidNotReceive()
                .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>());
        }
    }

    #endregion

    #region Test Helpers

    private static Func<CancellationToken, ValueTask<int?>> _GatedFactory(
        TaskCompletionSource started,
        TaskCompletionSource<int?> gate
    ) =>
        async ct =>
        {
            started.SetResult();
            return await gate.Task.WaitAsync(ct);
        };

    // Completes on the first invalidation the hybrid publishes. The background tail writes through the store before it
    // publishes, so the signal also means the new value landed.
    private static Task _SignalOnPublish(IHybridCacheBackplane publisher)
    {
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                published.TrySetResult();
                return ValueTask.CompletedTask;
            });

        return published.Task;
    }

    #endregion
}

/// <summary>
/// Shared fixture base for <see cref="HybridCache"/> unit tests: owns a <see cref="TimerSignalingFakeTimeProvider"/>, creates
/// tracked L1/L2 stores and hybrid caches, and disposes every created resource in reverse order at teardown.
/// </summary>
public abstract class HybridCacheTestBase : TestBase
{
    private readonly List<object> _disposables = [];

    protected TimerSignalingFakeTimeProvider FakeTime { get; } = new();

    protected static IHybridCacheBackplane CreateNoopBackplane()
    {
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
        return publisher;
    }

    protected static IHybridCacheBackplane CreateToggleableBackplane(
        Func<bool> shouldFail,
        string message = "Publish failed"
    )
    {
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                shouldFail() ? ValueTask.FromException(new InvalidOperationException(message)) : ValueTask.CompletedTask
            );
        return publisher;
    }

    protected static IHybridCacheBackplane CreateFaultingBackplane(string message = "Publish failed") =>
        CreateToggleableBackplane(static () => true, message);

    protected IInMemoryCache CreateLocalCache(TimeProvider? timeProvider = null, InMemoryCacheOptions? options = null)
    {
        var cache = new InMemoryCache(
            timeProvider ?? FakeTime,
            options ?? new InMemoryCacheOptions { CloneValues = true }
        );
        _disposables.Add(cache);
        return cache;
    }

    protected InMemoryRemoteCacheAdapter CreateRemoteAdapter(
        TimeProvider? timeProvider = null,
        InMemoryCacheOptions? options = null
    )
    {
        var inner = new InMemoryCache(
            timeProvider ?? FakeTime,
            options ?? new InMemoryCacheOptions { CloneValues = true }
        );
        _disposables.Add(inner);
        return new InMemoryRemoteCacheAdapter(inner);
    }

    protected HybridCache CreateHybridCache(
        IInMemoryCache l1,
        IRemoteCache l2,
        HybridCacheOptions? options = null,
        IHybridCacheBackplane? backplane = null,
        ILogger<HybridCache>? logger = null,
        TimeProvider? timeProvider = null,
        CacheEventsConfig? eventsConfig = null
    )
    {
        var cache = new HybridCache(
            l1,
            l2,
            backplane ?? CreateNoopBackplane(),
            options ?? new HybridCacheOptions(),
            logger: logger,
            timeProvider: timeProvider ?? FakeTime,
            eventsConfig: eventsConfig
        );
        _disposables.Add(cache);
        return cache;
    }

    protected (
        HybridCache Cache,
        IInMemoryCache L1,
        InMemoryRemoteCacheAdapter L2,
        IHybridCacheBackplane Backplane
    ) CreateCache(
        HybridCacheOptions? options = null,
        IHybridCacheBackplane? backplane = null,
        ILogger<HybridCache>? logger = null,
        TimeProvider? timeProvider = null,
        CacheEventsConfig? eventsConfig = null
    )
    {
        var clock = timeProvider ?? FakeTime;
        var l1 = CreateLocalCache(clock);
        var l2 = CreateRemoteAdapter(clock);
        var publisher = backplane ?? CreateNoopBackplane();
        var cache = CreateHybridCache(l1, l2, options, publisher, logger, clock, eventsConfig);
        return (cache, l1, l2, publisher);
    }

    private protected (
        HybridCache Cache,
        IInMemoryCache L1,
        TogglableRemoteCache L2,
        IHybridCacheBackplane Backplane
    ) CreateTogglableCache(
        HybridCacheOptions? options = null,
        IHybridCacheBackplane? backplane = null,
        ILogger<HybridCache>? logger = null,
        TimeProvider? timeProvider = null
    )
    {
        var clock = timeProvider ?? FakeTime;
        var l1 = CreateLocalCache(clock);
        var l2 = new TogglableRemoteCache(clock);
        _disposables.Add(l2);
        var publisher = backplane ?? CreateNoopBackplane();
        var cache = CreateHybridCache(l1, l2, options, publisher, logger, clock);
        return (cache, l1, l2, publisher);
    }

    private protected (
        HybridCache Cache,
        IInMemoryCache L1,
        GatedRemoteCache L2,
        IHybridCacheBackplane Backplane
    ) CreateGatedCache(
        HybridCacheOptions? options = null,
        IHybridCacheBackplane? backplane = null,
        ILogger<HybridCache>? logger = null,
        TimeProvider? timeProvider = null
    )
    {
        var clock = timeProvider ?? FakeTime;
        var l1 = CreateLocalCache(clock);
        var l2 = new GatedRemoteCache(clock);
        _disposables.Add(l2);
        var publisher = backplane ?? CreateNoopBackplane();
        var cache = CreateHybridCache(l1, l2, options, publisher, logger, clock);
        return (cache, l1, l2, publisher);
    }

    private protected (HybridCache Cache, IInMemoryCache L1) CreateThrowingReadCache(
        HybridCacheOptions? options = null,
        TimeProvider? timeProvider = null
    )
    {
        var clock = timeProvider ?? FakeTime;
        var l1 = CreateLocalCache(clock);
        var l2 = new ThrowingReadRemoteCache(clock);
        _disposables.Add(l2);
        var cache = CreateHybridCache(l1, l2, options, timeProvider: clock);
        return (cache, l1);
    }

    protected static CacheEntryOptions CreateFailSafeOptions(
        TimeSpan? duration = null,
        TimeSpan? failSafeMaxDuration = null,
        TimeSpan? throttleDuration = null
    ) =>
        new()
        {
            Duration = duration ?? TimeSpan.FromMinutes(5),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = failSafeMaxDuration ?? TimeSpan.FromHours(1),
            FailSafeThrottleDuration = throttleDuration ?? TimeSpan.FromSeconds(30),
        };

    protected async ValueTask PlantEntryAsync<T>(
        ICache store,
        string key,
        T value,
        TimeSpan logicalOffset,
        TimeSpan physicalOffset,
        TimeProvider? timeProvider = null,
        string[]? tags = null,
        DateTime? createdAt = null
    )
    {
        var now = (timeProvider ?? FakeTime).GetUtcNow().UtcDateTime;
        await ((IFactoryCacheStore)store).SetEntryAsync(
            key,
            new CacheStoreEntryWrite<T>
            {
                Value = value,
                IsNull = false,
                LogicalExpiresAt = now.Add(logicalOffset),
                PhysicalExpiresAt = now.Add(physicalOffset),
                Tags = tags,
                CreatedAt = createdAt,
            },
            AbortToken
        );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        for (var i = _disposables.Count - 1; i >= 0; i--)
        {
            switch (_disposables[i])
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable syncDisposable:
                    syncDisposable.Dispose();
                    break;
            }
        }

        _disposables.Clear();
        await base.DisposeAsyncCore().ConfigureAwait(false);
    }
}
