// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class HybridCacheL1FillOrderingTests : TestBase
{
    private readonly FakeTimeProvider _timeProvider = new();

    [Fact]
    public async Task should_not_fill_l1_with_a_value_read_before_a_peer_invalidation()
    {
        // given - the read has fetched the old value from L2 and is parked before it fills L1
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions { CloneValues = true });
        using var l2 = new GatedRemoteCache(_timeProvider);
        await using var cache = _CreateCache(l1, l2);
        var key = Faker.Random.AlphaNumeric(10);
        await l2.UpsertAsync(key, 1, TimeSpan.FromMinutes(5), AbortToken);
        l2.ReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = cache.GetAsync<int>(key, AbortToken).AsTask();
        await l2.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // when - a peer's write invalidates the key, then the parked read finishes
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = "peer", Key = key },
            AbortToken
        );
        l2.ReadGate.SetResult();
        var result = await read.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);

        // then - the read still answers, but L1 does not keep the value the invalidation superseded
        result.Value.Should().Be(1);
        (await l1.GetAsync<int>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_fill_l1_when_nothing_changed_the_key_during_the_read()
    {
        // given
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions { CloneValues = true });
        using var l2 = new GatedRemoteCache(_timeProvider);
        await using var cache = _CreateCache(l1, l2);
        var key = Faker.Random.AlphaNumeric(10);
        await l2.UpsertAsync(key, 1, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var result = await cache.GetAsync<int>(key, AbortToken);

        // then
        result.Value.Should().Be(1);
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_invalidate_an_in_flight_first_l1_fill_only_when_the_tag_matches(bool matches)
    {
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        using var l2 = new GatedRemoteCache(_timeProvider);
        await using var cache = _CreateCache(l1, l2);
        const string key = "entry";
        const string tag = "entry-tag";
        var options = new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = [tag] };
        await l2.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("value"), options, AbortToken);
        l2.ReadResponseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = cache.GetAsync<string>(key, AbortToken).AsTask();
        await l2.ReadSnapshotCaptured.Task.Bounded();

        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        try
        {
            await cache.HandleInvalidationAsync(
                new CacheInvalidationMessage { InstanceId = "peer", Tag = matches ? tag : "unrelated" },
                AbortToken
            );
        }
        finally
        {
            l2.ReadResponseGate.SetResult();
        }

        (await read).Value.Should().Be("value");
        (await l1.GetAsync<string>(key, AbortToken)).HasValue.Should().Be(!matches);
    }

    [Fact]
    public async Task should_refill_from_l2_after_successful_compare_and_set_responses_arrive_out_of_order()
    {
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        using var l2 = new GatedRemoteCache(_timeProvider);
        await using var cache = _CreateCache(l1, l2);
        const string key = "value";
        var lifetime = TimeSpan.FromMinutes(5);
        await l2.UpsertAsync(key, 1, lifetime, AbortToken);

        var readGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var responseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        l2.ReadResponseGate = readGate;
        var coldRead = cache.GetAsync<int>(key, AbortToken).AsTask();
        await l2.ReadSnapshotCaptured.Task.Bounded();

        l2.ReplaceIfEqualResponseGate = responseGate;
        var earlier = cache.TryReplaceIfEqualAsync(key, 1, 2, lifetime, AbortToken).AsTask();
        try
        {
            await l2.ReplaceIfEqualCommitted.Task.Bounded();
            l2.ReplaceIfEqualResponseGate = null;
            (await cache.TryReplaceIfEqualAsync(key, 2, 3, lifetime, AbortToken)).Should().BeTrue();
        }
        finally
        {
            responseGate.TrySetResult();
            readGate.TrySetResult();
        }

        (await earlier).Should().BeTrue();
        (await coldRead).Value.Should().Be(1);
        (await cache.GetAsync<int>(key, AbortToken)).Value.Should().Be(3);
    }

    [Fact]
    public async Task should_drop_the_local_counter_after_an_increment_instead_of_writing_its_result()
    {
        // given - concurrent increments finish in either order, so a written result could move L1 backwards
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions { CloneValues = true });
        using var l2 = new GatedRemoteCache(_timeProvider);
        await using var cache = _CreateCache(l1, l2);
        var key = Faker.Random.AlphaNumeric(10);
        await l1.UpsertAsync(key, 4L, TimeSpan.FromMinutes(5), AbortToken);

        // when
        var total = await cache.IncrementAsync(key, 1L, TimeSpan.FromMinutes(5), AbortToken);

        // then - L1 holds nothing, and the next read takes the total from L2
        total.Should().Be(1L);
        (await l1.GetAsync<long>(key, AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(1L);
    }

    [Fact]
    public async Task should_not_delete_concurrent_l1_write_when_stale_l2_fill_checks_generation_after_commit()
    {
        // given — L2 holds old value 1; L1 hook injects a degraded UpsertAsync(key, 2) right after the L2 fill commits to L1
        using var innerL1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var l1 = new PostSetHookInMemoryCache(innerL1);
        using var l2Inner = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        using var l2 = new TogglableRemoteCache(l2Inner);
        await l2Inner.UpsertAsync("k", 1, TimeSpan.FromMinutes(5), AbortToken);

        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
        await using var cache = new HybridCache(
            l1,
            l2,
            publisher,
            new HybridCacheOptions { InstanceId = "this-node", EnableAutoRecovery = true },
            timeProvider: _timeProvider
        );

        var injected = false;
        l1.AfterSetEntry = async key =>
        {
            if (injected)
            {
                return;
            }

            injected = true;
            _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
            l2.FailWrites = true;
            await cache.UpsertAsync(key, 2, TimeSpan.FromMinutes(5), AbortToken);
        };

        // when — cold L2 read promotes 1 to L1, concurrent degraded write overwrites L1 with 2, then fill runs post-check
        var read = await cache.GetAsync<int>("k", AbortToken);

        // then — L1 keeps the newer write 2, and auto-recovery replays 2 to L2 instead of dropping it as obsolete
        read.Value.Should().Be(1);
        (await innerL1.GetAsync<int>("k", AbortToken)).Value.Should().Be(2);

        l2.FailWrites = false;
        _timeProvider.Advance(TimeSpan.FromSeconds(5));
        await cache.RecoveryQueue!.ProcessAsync(AbortToken);
        (await l2Inner.GetAsync<int>("k", AbortToken)).Value.Should().Be(2);
    }

    [Fact]
    public async Task should_not_fill_l1_from_plain_remote_cache_read_after_concurrent_invalidation()
    {
        // given — a plain IRemoteCache (not IFactoryCacheStore) parked on GetWithExpirationAsync
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readGate = new TaskCompletionSource<CacheValueWithExpiration<int>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetWithExpirationAsync<int>("k", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                readStarted.TrySetResult();
                return new ValueTask<CacheValueWithExpiration<int>>(readGate.Task);
            });
        await using var cache = _CreateCache(l1, l2);

        var read = cache.GetAsync<int>("k", AbortToken).AsTask();
        await readStarted.Task.Bounded();

        // when — peer invalidation arrives before the plain L2 read finishes
        await cache.HandleInvalidationAsync(
            new CacheInvalidationMessage { InstanceId = "peer", Key = "k" },
            AbortToken
        );
        readGate.SetResult(
            new CacheValueWithExpiration<int>(new CacheValue<int>(1, hasValue: true), TimeSpan.FromMinutes(5))
        );
        var result = await read.Bounded();

        // then — L1 is not populated with the stale pre-invalidation value
        result.Value.Should().Be(1);
        (await l1.GetAsync<int>("k", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_overwrite_newer_upsert_entry_write_with_in_flight_stale_l2_read()
    {
        // given — cold L2 read parked after fetching V1
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        using var l2 = new GatedRemoteCache(_timeProvider);
        await using var cache = _CreateCache(l1, l2);
        const string key = "k";
        await l2.UpsertAsync(key, 1, TimeSpan.FromMinutes(5), AbortToken);

        l2.ReadResponseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = cache.GetAsync<int>(key, AbortToken).AsTask();
        await l2.ReadSnapshotCaptured.Task.Bounded();

        // when — UpsertEntryAsync writes V2 while the stale read is parked, then the read finishes
        try
        {
            await cache.UpsertEntryAsync(
                key,
                2,
                new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5) },
                AbortToken
            );
        }
        finally
        {
            l2.ReadResponseGate.SetResult();
        }

        (await read.Bounded()).Value.Should().Be(1);

        // then — L1 keeps V2 instead of being overwritten by stale V1
        (await l1.GetAsync<int>(key, AbortToken)).Value.Should().Be(2);
    }

    [Fact]
    public async Task should_not_resurrect_pre_clear_value_from_plain_remote_cache_when_l1_uses_seedable_markers()
    {
        // given — InMemoryCache L1 (implements ISeedableTagMarkerCache) + plain IRemoteCache L2
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readGate = new TaskCompletionSource<IDictionary<string, CacheValueWithExpiration<string>>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetAllWithExpirationAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                readStarted.TrySetResult();
                return new ValueTask<IDictionary<string, CacheValueWithExpiration<string>>>(readGate.Task);
            });
        l2.ClearAsync(Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        await using var cache = _CreateCache(l1, l2);

        var read = cache.GetAllAsync<string>(["k"], AbortToken).AsTask();
        await readStarted.Task.Bounded();

        // when — ClearAsync runs while the plain L2 read is in flight, then the pre-clear value returns
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await cache.ClearAsync(AbortToken);
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        readGate.SetResult(
            new Dictionary<string, CacheValueWithExpiration<string>>(StringComparer.Ordinal)
            {
                ["k"] = new(new CacheValue<string>("stale", hasValue: true), TimeSpan.FromMinutes(5)),
            }
        );
        await read.Bounded();

        // then — L1 must not keep the pre-clear value with a post-clear CreatedAt
        (await l1.GetAsync<string>("k", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_overcount_local_cache_hits_on_duplicate_keys_and_should_promote_cached_null_on_plain_l2()
    {
        // given — plain IRemoteCache returning a cached null for "null-key" and missing "missing-key"
        using var l1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetAllWithExpirationAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var requested = call.ArgAt<IEnumerable<string>>(0);
                var result = new Dictionary<string, CacheValueWithExpiration<string>>(StringComparer.Ordinal);
                foreach (var key in requested)
                {
                    if (string.Equals(key, "null-key", StringComparison.Ordinal))
                    {
                        result[key] = new(CacheValue<string>.Null, TimeSpan.FromMinutes(5));
                    }
                }

                return result;
            });
        await using var cache = _CreateCache(l1, l2);

        // when — duplicate absent keys are requested
        await cache.GetAllAsync<string>(["missing-key", "missing-key", "missing-key"], AbortToken);

        // then — zero L1 hits recorded
        cache.LocalCacheHits.Should().Be(0);

        // when — cached null is fetched twice via GetAllAsync
        var first = await cache.GetAllAsync<string>(["null-key"], AbortToken);
        var second = await cache.GetAllAsync<string>(["null-key"], AbortToken);

        // then — cached null was promoted to L1 on first read and hit L1 on second read
        first["null-key"].IsNull.Should().BeTrue();
        second["null-key"].IsNull.Should().BeTrue();
        cache.LocalCacheHits.Should().Be(1);
    }

    private sealed class PostSetHookInMemoryCache(InMemoryCache inner)
        : IInMemoryCache,
            IFactoryCacheStore,
            IStampedCacheStore
    {
        private int _removeIfStampMatchesCalls;

        public Func<string, ValueTask>? AfterSetEntry { get; set; }

        public Func<string, ValueTask>? AfterUpsert { get; set; }

        public int RemoveIfStampMatchesCalls => Volatile.Read(ref _removeIfStampMatchesCalls);

        public CacheEntryOptions? DefaultEntryOptions => inner.DefaultEntryOptions;
        public ICacheEvents Events => inner.Events;

        ValueTask<(bool Committed, string? ConcurrencyStamp)> IStampedCacheStore.SetEntryWithStampAsync<T>(
            string key,
            in CacheStoreEntryWrite<T> entry,
            CancellationToken cancellationToken
        )
            where T : default => _SetEntryWithStampCoreAsync(key, entry, cancellationToken);

        private async ValueTask<(bool Committed, string? ConcurrencyStamp)> _SetEntryWithStampCoreAsync<T>(
            string key,
            CacheStoreEntryWrite<T> entry,
            CancellationToken cancellationToken
        )
        {
            var result = await ((IStampedCacheStore)inner)
                .SetEntryWithStampAsync(key, in entry, cancellationToken)
                .ConfigureAwait(false);
            if (result.Committed && AfterSetEntry is not null)
            {
                await AfterSetEntry(key).ConfigureAwait(false);
            }

            return result;
        }

        async ValueTask<(
            bool Committed,
            string? ConcurrencyStamp,
            DateTime? PhysicalExpiresAt,
            DateTime? CreatedAt
        )> IStampedCacheStore.UpsertWithStampAsync<T>(
            string key,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken
        )
            where T : default
        {
            var result = await ((IStampedCacheStore)inner)
                .UpsertWithStampAsync(key, value, expiration, cancellationToken)
                .ConfigureAwait(false);
            if (result.Committed && AfterUpsert is not null)
            {
                await AfterUpsert(key).ConfigureAwait(false);
            }

            return result;
        }

        ValueTask<bool> IStampedCacheStore.RemoveIfStampMatchesAsync(
            string key,
            string expectedConcurrencyStamp,
            CancellationToken cancellationToken
        )
        {
            Interlocked.Increment(ref _removeIfStampMatchesCalls);
            return ((IStampedCacheStore)inner).RemoveIfStampMatchesAsync(
                key,
                expectedConcurrencyStamp,
                cancellationToken
            );
        }

        ValueTask<bool> IFactoryCacheStore.SetEntryAsync<T>(
            string key,
            in CacheStoreEntryWrite<T> entry,
            CancellationToken cancellationToken
        ) => _SetEntryCoreAsync(key, entry, cancellationToken);

        private async ValueTask<bool> _SetEntryCoreAsync<T>(
            string key,
            CacheStoreEntryWrite<T> entry,
            CancellationToken cancellationToken
        )
        {
            var committed = await ((IFactoryCacheStore)inner)
                .SetEntryAsync(key, in entry, cancellationToken)
                .ConfigureAwait(false);
            if (committed && AfterSetEntry is not null)
            {
                await AfterSetEntry(key).ConfigureAwait(false);
            }

            return committed;
        }

        ValueTask<CacheStoreEntry<T>> IFactoryCacheStore.TryGetEntryAsync<T>(
            string key,
            FactoryCacheReadOptions readOptions,
            CancellationToken cancellationToken
        ) => ((IFactoryCacheStore)inner).TryGetEntryAsync<T>(key, readOptions, cancellationToken);

        ValueTask<CacheStoreEntry<T>[]> IFactoryCacheStore.TryGetAllEntriesAsync<T>(
            IReadOnlyList<string> keys,
            FactoryCacheReadOptions readOptions,
            CancellationToken cancellationToken
        ) => ((IFactoryCacheStore)inner).TryGetAllEntriesAsync<T>(keys, readOptions, cancellationToken);

        ValueTask IFactoryCacheStore.TryRearmSlidingAsync(
            string key,
            TimeSpan slidingExpiration,
            DateTime physicalExpiresAt,
            DateTime now,
            CancellationToken cancellationToken
        ) =>
            ((IFactoryCacheStore)inner).TryRearmSlidingAsync(
                key,
                slidingExpiration,
                physicalExpiresAt,
                now,
                cancellationToken
            );

        public ValueTask<CacheValue<T>> GetOrAddAsync<T>(
            string key,
            Func<CancellationToken, ValueTask<T?>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) => inner.GetOrAddAsync(key, factory, options, cancellationToken);

        public ValueTask<CacheValue<T>> GetOrAddAsync<T>(
            string key,
            Func<CacheFactoryContext<T>, CancellationToken, ValueTask<CacheFactoryResult<T>>> factory,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) => inner.GetOrAddAsync(key, factory, options, cancellationToken);

        public ValueTask<bool> UpsertAsync<T>(
            string key,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.UpsertAsync(key, value, expiration, cancellationToken);

        public ValueTask<bool> UpsertEntryAsync<T>(
            string key,
            T? value,
            CacheEntryOptions options,
            CancellationToken cancellationToken = default
        ) => inner.UpsertEntryAsync(key, value, options, cancellationToken);

        public ValueTask<int> UpsertAllAsync<T>(
            IDictionary<string, T> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.UpsertAllAsync(value, expiration, cancellationToken);

        public ValueTask<bool> TryInsertAsync<T>(
            string key,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.TryInsertAsync(key, value, expiration, cancellationToken);

        public ValueTask<int> TryInsertAllAsync<T>(
            IDictionary<string, T> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.TryInsertAllAsync(value, expiration, cancellationToken);

        public ValueTask<bool> TryReplaceAsync<T>(
            string key,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.TryReplaceAsync(key, value, expiration, cancellationToken);

        public ValueTask<bool> TryReplaceIfEqualAsync<T>(
            string key,
            T? expected,
            T? value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.TryReplaceIfEqualAsync(key, expected, value, expiration, cancellationToken);

        public ValueTask<double> IncrementAsync(
            string key,
            double amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.IncrementAsync(key, amount, expiration, cancellationToken);

        public ValueTask<long> IncrementAsync(
            string key,
            long amount,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.IncrementAsync(key, amount, expiration, cancellationToken);

        public ValueTask<double> SetIfHigherAsync(
            string key,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetIfHigherAsync(key, value, expiration, cancellationToken);

        public ValueTask<long> SetIfHigherAsync(
            string key,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetIfHigherAsync(key, value, expiration, cancellationToken);

        public ValueTask<double> SetIfLowerAsync(
            string key,
            double value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetIfLowerAsync(key, value, expiration, cancellationToken);

        public ValueTask<long> SetIfLowerAsync(
            string key,
            long value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetIfLowerAsync(key, value, expiration, cancellationToken);

        public ValueTask<long> SetAddAsync<T>(
            string key,
            IEnumerable<T> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetAddAsync(key, value, expiration, cancellationToken);

        public ValueTask<IDictionary<string, CacheValue<T>>> GetAllAsync<T>(
            IEnumerable<string> cacheKeys,
            CancellationToken cancellationToken = default
        ) => inner.GetAllAsync<T>(cacheKeys, cancellationToken);

        public ValueTask<IDictionary<string, CacheValue<T>>> GetByPrefixAsync<T>(
            string prefix,
            CancellationToken cancellationToken = default
        ) => inner.GetByPrefixAsync<T>(prefix, cancellationToken);

        public ValueTask<IReadOnlyList<string>> GetAllKeysByPrefixAsync(
            string prefix,
            CancellationToken cancellationToken = default
        ) => inner.GetAllKeysByPrefixAsync(prefix, cancellationToken);

        public ValueTask<CacheValue<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default) =>
            inner.GetAsync<T>(key, cancellationToken);

        public ValueTask<long> GetCountAsync(string prefix = "", CancellationToken cancellationToken = default) =>
            inner.GetCountAsync(prefix, cancellationToken);

        public ValueTask<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(key, cancellationToken);

        public ValueTask<TimeSpan?> GetExpirationAsync(string key, CancellationToken cancellationToken = default) =>
            inner.GetExpirationAsync(key, cancellationToken);

        public ValueTask<CacheValue<ICollection<T>>> GetSetAsync<T>(
            string key,
            int pageIndex = 1,
            int pageSize = 100,
            CancellationToken cancellationToken = default
        ) => inner.GetSetAsync<T>(key, pageIndex, pageSize, cancellationToken);

        public ValueTask<CacheValue<ICollection<T>>> GetAllSetMembersAsync<T>(
            string key,
            CancellationToken cancellationToken = default
        ) => inner.GetAllSetMembersAsync<T>(key, cancellationToken);

        public ValueTask RefreshAsync(string key, CancellationToken cancellationToken = default) =>
            inner.RefreshAsync(key, cancellationToken);

        public ValueTask<bool> RemoveAsync(string key, CancellationToken cancellationToken = default) =>
            inner.RemoveAsync(key, cancellationToken);

        public ValueTask<bool> ExpireAsync(string key, CancellationToken cancellationToken = default) =>
            inner.ExpireAsync(key, cancellationToken);

        public ValueTask<bool> RemoveIfEqualAsync<T>(
            string key,
            T? expected,
            CancellationToken cancellationToken = default
        ) => inner.RemoveIfEqualAsync(key, expected, cancellationToken);

        public ValueTask<int> RemoveAllAsync(
            IEnumerable<string> cacheKeys,
            CancellationToken cancellationToken = default
        ) => inner.RemoveAllAsync(cacheKeys, cancellationToken);

        public ValueTask<int> RemoveByPrefixAsync(string prefix, CancellationToken cancellationToken = default) =>
            inner.RemoveByPrefixAsync(prefix, cancellationToken);

        public ValueTask RemoveByTagAsync(string tag, CancellationToken cancellationToken = default) =>
            inner.RemoveByTagAsync(tag, cancellationToken);

        public ValueTask ClearAsync(CancellationToken cancellationToken = default) =>
            inner.ClearAsync(cancellationToken);

        public ValueTask<long> SetRemoveAsync<T>(
            string key,
            IEnumerable<T> value,
            TimeSpan? expiration,
            CancellationToken cancellationToken = default
        ) => inner.SetRemoveAsync(key, value, expiration, cancellationToken);

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) =>
            inner.FlushAsync(cancellationToken);
    }

    private sealed class MutableBox
    {
        public int Value { get; set; }
    }

    [Fact]
    public async Task should_evict_overtaken_framed_l1_fill_under_clone_values_for_reference_equality_type()
    {
        // given — CloneValues=true with a reference-equality DTO; peer invalidation fires during L1 fill
        var key = Faker.Random.AlphaNumeric(10);
        HybridCache? cache = null;
        var invalidated = false;
        using var l1 = new InMemoryCache(
            _timeProvider,
            new InMemoryCacheOptions
            {
                CloneValues = true,
                SizeCalculator = _ =>
                {
                    if (!invalidated && cache is not null)
                    {
                        invalidated = true;
                        cache
                            .HandleInvalidationAsync(
                                new CacheInvalidationMessage { InstanceId = "peer", Key = key },
                                AbortToken
                            )
                            .AsTask()
                            .GetAwaiter()
                            .GetResult();
                    }

                    return 1;
                },
            }
        );
        using var l2 = new GatedRemoteCache(_timeProvider);
        await l2.UpsertAsync(key, new MutableBox { Value = 1 }, TimeSpan.FromMinutes(5), AbortToken);
        await using var hybrid = _CreateCache(l1, l2);
        cache = hybrid;

        // when — cold read fills L1 while peer invalidation overtakes it mid-write
        var read = await hybrid.GetAsync<MutableBox>(key, AbortToken);

        // then — the overtaken fill must be evicted from L1 despite CloneValues cloning on read-back
        invalidated.Should().BeTrue();
        read.Value!.Value.Should().Be(1);
        (await l1.GetAsync<MutableBox>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_evict_overtaken_plain_l1_fill_under_clone_values_for_reference_equality_type()
    {
        // given — plain IRemoteCache (non-IFactoryCacheStore) and CloneValues=true with a reference-equality DTO
        var key = Faker.Random.AlphaNumeric(10);
        HybridCache? cache = null;
        var invalidated = false;
        using var l1 = new InMemoryCache(
            _timeProvider,
            new InMemoryCacheOptions
            {
                CloneValues = true,
                SizeCalculator = _ =>
                {
                    if (!invalidated && cache is not null)
                    {
                        invalidated = true;
                        cache
                            .HandleInvalidationAsync(
                                new CacheInvalidationMessage { InstanceId = "peer", Key = key },
                                AbortToken
                            )
                            .AsTask()
                            .GetAwaiter()
                            .GetResult();
                    }

                    return 1;
                },
            }
        );
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetWithExpirationAsync<MutableBox>(key, Arg.Any<CancellationToken>())
            .Returns(
                new ValueTask<CacheValueWithExpiration<MutableBox>>(
                    new CacheValueWithExpiration<MutableBox>(
                        new CacheValue<MutableBox>(new MutableBox { Value = 1 }, hasValue: true),
                        TimeSpan.FromMinutes(5)
                    )
                )
            );
        await using var hybrid = _CreateCache(l1, l2);
        cache = hybrid;

        // when
        var read = await hybrid.GetAsync<MutableBox>(key, AbortToken);

        // then — overtaken plain fill must be evicted from L1
        invalidated.Should().BeTrue();
        read.Value!.Value.Should().Be(1);
        (await l1.GetAsync<MutableBox>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_preserve_newer_concurrent_write_over_overtaken_l1_fill_under_clone_values()
    {
        // given — a newer write lands right after the stale fill commits to L1
        var key = Faker.Random.AlphaNumeric(10);
        using var innerL1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions { CloneValues = true });
        var l1 = new PostSetHookInMemoryCache(innerL1);
        using var l2 = new GatedRemoteCache(_timeProvider);
        await l2.UpsertAsync(key, new MutableBox { Value = 1 }, TimeSpan.FromMinutes(5), AbortToken);
        await using var hybrid = _CreateCache(l1, l2);

        var replaced = false;
        l1.AfterSetEntry = async hookKey =>
        {
            if (replaced || !string.Equals(hookKey, key, StringComparison.Ordinal))
            {
                return;
            }

            replaced = true;
            await hybrid.UpsertAsync(key, new MutableBox { Value = 2 }, TimeSpan.FromMinutes(5), AbortToken);
        };

        // when
        _ = await hybrid.GetAsync<MutableBox>(key, AbortToken);

        // then — rollback of the overtaken fill must use stamp-matched removal and keep the newer concurrent write intact
        replaced.Should().BeTrue();
        l1.RemoveIfStampMatchesCalls.Should().Be(1);
        (await innerL1.GetAsync<MutableBox>(key, AbortToken)).Value!.Value.Should().Be(2);
    }

    [Fact]
    public async Task should_preserve_newer_concurrent_write_over_overtaken_plain_l1_fill_under_clone_values()
    {
        // given — plain IRemoteCache (non-IFactoryCacheStore); a newer write lands right after the stale fill commits
        var key = Faker.Random.AlphaNumeric(10);
        using var innerL1 = new InMemoryCache(_timeProvider, new InMemoryCacheOptions { CloneValues = true });
        var l1 = new PostSetHookInMemoryCache(innerL1);
        var l2 = Substitute.For<IRemoteCache>();
        l2.GetWithExpirationAsync<MutableBox>(key, Arg.Any<CancellationToken>())
            .Returns(
                new ValueTask<CacheValueWithExpiration<MutableBox>>(
                    new CacheValueWithExpiration<MutableBox>(
                        new CacheValue<MutableBox>(new MutableBox { Value = 1 }, hasValue: true),
                        TimeSpan.FromMinutes(5)
                    )
                )
            );
        l2.UpsertAsync(key, Arg.Any<MutableBox?>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);
        await using var hybrid = _CreateCache(l1, l2);

        var replaced = false;
        l1.AfterUpsert = async hookKey =>
        {
            if (replaced || !string.Equals(hookKey, key, StringComparison.Ordinal))
            {
                return;
            }

            replaced = true;
            await hybrid.UpsertAsync(key, new MutableBox { Value = 2 }, TimeSpan.FromMinutes(5), AbortToken);
        };

        // when
        _ = await hybrid.GetAsync<MutableBox>(key, AbortToken);

        // then — stamp-matched rollback of the overtaken plain fill must keep the newer concurrent write intact
        replaced.Should().BeTrue();
        l1.RemoveIfStampMatchesCalls.Should().Be(1);
        (await innerL1.GetAsync<MutableBox>(key, AbortToken)).Value!.Value.Should().Be(2);
    }

    [Fact]
    public async Task should_queue_degraded_scalar_upsert_under_clone_values_when_unrelated_l1_generation_moves()
    {
        // given — CloneValues=true L1 with an unrelated global L1 generation bump during degraded scalar UpsertAsync
        var key = Faker.Random.AlphaNumeric(10);
        HybridCache? cache = null;
        var bumped = false;
        using var l1 = new InMemoryCache(
            _timeProvider,
            new InMemoryCacheOptions
            {
                CloneValues = true,
                SizeCalculator = _ =>
                {
                    if (!bumped && cache is not null)
                    {
                        bumped = true;
                        // Bumps global L1 generation without touching `key`.
                        cache
                            .HandleInvalidationAsync(
                                new CacheInvalidationMessage { InstanceId = "peer", Keys = ["other-key"] },
                                AbortToken
                            )
                            .AsTask()
                            .GetAwaiter()
                            .GetResult();
                    }

                    return 1;
                },
            }
        );
        using var l2Inner = new InMemoryCache(_timeProvider, new InMemoryCacheOptions { CloneValues = true });
        using var l2 = new TogglableRemoteCache(l2Inner);
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);
        await using var hybrid = new HybridCache(
            l1,
            l2,
            publisher,
            new HybridCacheOptions { InstanceId = "this-node", EnableAutoRecovery = true },
            timeProvider: _timeProvider
        );
        cache = hybrid;

        // when — degraded scalar upsert writes a reference-equality DTO to L1
        l2.FailWrites = true;
        var updated = await hybrid.UpsertAsync(key, new MutableBox { Value = 42 }, TimeSpan.FromMinutes(5), AbortToken);

        // then — write must still be queued and replay to L2 upon recovery
        bumped.Should().BeTrue();
        updated.Should().BeTrue();
        hybrid.RecoveryQueue!.Contains(key).Should().BeTrue();

        l2.FailWrites = false;
        _timeProvider.Advance(TimeSpan.FromSeconds(5));
        await hybrid.RecoveryQueue.ProcessAsync(AbortToken);
        (await l2Inner.GetAsync<MutableBox>(key, AbortToken)).Value!.Value.Should().Be(42);
    }

    private HybridCache _CreateCache(IInMemoryCache l1, IRemoteCache l2)
    {
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);

        return new HybridCache(
            l1,
            l2,
            publisher,
            new HybridCacheOptions { InstanceId = "this-node" },
            timeProvider: _timeProvider
        );
    }
}
