// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryCacheCapacityPolicyTests : TestBase
{
    private const int _MaxItems = 3;

    private static readonly TimeSpan _Ttl = TimeSpan.FromMinutes(5);

    private readonly FakeTimeProvider _timeProvider = new();
    private readonly List<InMemoryCache> _caches = [];

    protected override ValueTask DisposeAsyncCore()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }

        return base.DisposeAsyncCore();
    }

    [Fact]
    public void should_evict_by_default()
    {
        new InMemoryCacheOptions().CapacityPolicy.Should().Be(InMemoryCacheCapacityPolicy.EvictLru);
    }

    [Fact]
    public async Task should_never_evict_a_live_entry_when_new_keys_are_sprayed()
    {
        // given
        var cache = _CreateCache();
        await _FillAsync(cache);

        // when - far more distinct keys than one compaction would evict, across several maintenance intervals
        for (var i = 0; i < 100; i++)
        {
            var key = $"spray-{i}";
            var act = async () => await cache.IncrementAsync(key, 1L, _Ttl, AbortToken);
            await act.Should().ThrowAsync<CacheCapacityExceededException>();
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
        }

        // then
        for (var i = 0; i < _MaxItems; i++)
        {
            (await cache.GetAsync<long>($"live-{i}", AbortToken)).Value.Should().Be(1);
        }

        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(_MaxItems);
    }

    public static TheoryData<string> NewKeyWrites =>
        [
            "upsert",
            "upsert-entry",
            "try-insert",
            "upsert-all",
            "try-insert-all",
            "increment",
            "increment-double",
            "set-if-higher",
            "set-if-lower",
            "set-add",
            "get-or-add",
        ];

    [Theory]
    [MemberData(nameof(NewKeyWrites))]
    public async Task should_refuse_a_new_key_at_the_item_cap_on_every_write_path(string write)
    {
        // given
        var cache = _CreateCache();
        await _FillAsync(cache);
        const string secretKey = "user@example.com";

        // when
        var act = () => _WriteAsync(cache, write, secretKey);

        // then
        var exception = (await act.Should().ThrowAsync<CacheCapacityExceededException>()).Which;
        exception.Message.Should().NotContain(secretKey).And.Contain("MaxItems: 3");
        (await cache.ExistsAsync(secretKey, AbortToken)).Should().BeFalse();
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(_MaxItems);
    }

    [Theory]
    [MemberData(nameof(NewKeyWrites))]
    public async Task should_accept_a_new_key_on_every_write_path_after_a_removal_frees_a_slot(string write)
    {
        // given
        var cache = _CreateCache();
        await _FillAsync(cache);
        (await cache.RemoveAsync("live-0", AbortToken)).Should().BeTrue();

        // when
        await _WriteAsync(cache, write, "new");

        // then - the write took the only free slot
        (await cache.ExistsAsync("new", AbortToken)).Should().BeTrue();
        var act = () => _WriteAsync(cache, write, "another");
        await act.Should().ThrowAsync<CacheCapacityExceededException>();
    }

    [Fact]
    public async Task should_keep_updating_existing_keys_at_the_item_cap()
    {
        // given
        var cache = _CreateCache();
        await _FillAsync(cache);

        // when
        var incremented = await cache.IncrementAsync("live-0", 4L, _Ttl, AbortToken);
        var upserted = await cache.UpsertAsync("live-1", 7L, _Ttl, AbortToken);
        var swapped = await cache.TryReplaceIfEqualAsync("live-1", 7L, 8L, _Ttl, AbortToken);
        var replaced = await cache.TryReplaceAsync("live-2", 9L, _Ttl, AbortToken);
        var duplicate = await cache.TryInsertAsync("live-2", 0L, _Ttl, AbortToken);

        // then
        incremented.Should().Be(5);
        upserted.Should().BeTrue();
        swapped.Should().BeTrue();
        replaced.Should().BeTrue();
        duplicate.Should().BeFalse();
        (await cache.GetAsync<long>("live-1", AbortToken)).Value.Should().Be(8);
        (await cache.GetAsync<long>("live-2", AbortToken)).Value.Should().Be(9);
    }

    [Fact]
    public async Task should_reap_only_expired_entries_when_a_new_key_needs_room()
    {
        // given
        var cache = _CreateCache();
        await cache.UpsertAsync("short", 1L, TimeSpan.FromMinutes(1), AbortToken);
        await cache.UpsertAsync("long", 1L, _Ttl, AbortToken);
        await cache.UpsertAsync("forever", 1L, expiration: null, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(1));

        // when
        await cache.UpsertAsync("new", 1L, _Ttl, AbortToken);

        // then
        (await cache.ExistsAsync("long", AbortToken)).Should().BeTrue();
        (await cache.ExistsAsync("forever", AbortToken)).Should().BeTrue();
        var act = async () => await cache.UpsertAsync("another", 1L, _Ttl, AbortToken);
        await act.Should().ThrowAsync<CacheCapacityExceededException>();
    }

    [Fact]
    public async Task should_reap_again_when_a_survivor_of_the_first_reap_expires()
    {
        // given - the first reap must re-arm on the soonest survivor
        var cache = _CreateCache();
        await cache.UpsertAsync("first", 1L, TimeSpan.FromMinutes(1), AbortToken);
        await cache.UpsertAsync("second", 1L, TimeSpan.FromMinutes(2), AbortToken);
        await cache.UpsertAsync("third", 1L, _Ttl, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await cache.UpsertAsync("replaces-first", 1L, _Ttl, AbortToken);

        // when
        _timeProvider.Advance(TimeSpan.FromMinutes(1));
        await cache.UpsertAsync("replaces-second", 1L, _Ttl, AbortToken);

        // then
        (await cache.ExistsAsync("third", AbortToken)).Should().BeTrue();
        (await cache.ExistsAsync("replaces-first", AbortToken)).Should().BeTrue();
        (await cache.ExistsAsync("replaces-second", AbortToken)).Should().BeTrue();
    }

    [Theory]
    [InlineData("logical-expiry")]
    [InlineData("expire")]
    [InlineData("tag")]
    [InlineData("clear")]
    public async Task should_reap_a_fail_safe_reserve_no_read_would_serve(string invalidation)
    {
        // given - the reserve's physical expiry is hours away, so only its logical state frees the slot
        var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = 1, CapacityPolicy = _Reject });
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromMinutes(1),
            IsFailSafeEnabled = true,
            FailSafeMaxDuration = TimeSpan.FromHours(5),
            Tags = ["users"],
        };
        await cache.UpsertEntryAsync("reserve", 1L, options, AbortToken);
        var refused = async () => await cache.UpsertAsync("new", 1L, _Ttl, AbortToken);
        await refused.Should().ThrowAsync<CacheCapacityExceededException>();
        _timeProvider.Advance(TimeSpan.FromSeconds(1));

        // when
        switch (invalidation)
        {
            case "logical-expiry":
                _timeProvider.Advance(TimeSpan.FromMinutes(1));
                break;
            case "expire":
                await cache.ExpireAsync("reserve", AbortToken);
                break;
            case "tag":
                await cache.RemoveByTagAsync("users", AbortToken);
                break;
            case "clear":
                await cache.ClearAsync(AbortToken);
                break;
        }

        await cache.UpsertAsync("new", 1L, _Ttl, AbortToken);

        // then
        (await cache.ExistsAsync("new", AbortToken)).Should().BeTrue();
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_reap_a_set_whose_longest_lived_member_was_removed()
    {
        // given - dropping "late" brings the set's expiry forward to "early"
        var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = 1, CapacityPolicy = _Reject });
        await cache.SetAddAsync("set", ["late"], TimeSpan.FromHours(1), AbortToken);
        await cache.SetAddAsync("set", ["early"], TimeSpan.FromMinutes(1), AbortToken);
        await cache.SetRemoveAsync("set", ["late"], expiration: null, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(1));

        // when
        await cache.UpsertAsync("new", 1L, _Ttl, AbortToken);

        // then
        (await cache.ExistsAsync("new", AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_refuse_growth_past_the_memory_cap_and_keep_the_stored_value()
    {
        // given - one byte per character, 10 bytes in all
        var cache = _CreateSizedCache(maxMemorySize: 10);
        await cache.UpsertAsync("a", "12345", _Ttl, AbortToken);
        await cache.UpsertAsync("b", "1234", _Ttl, AbortToken);

        // when
        var insert = async () => await cache.UpsertAsync("c", "12", _Ttl, AbortToken);
        var grow = async () => await cache.UpsertAsync("a", "1234567", _Ttl, AbortToken);
        var replace = async () => await cache.TryReplaceAsync("a", "1234567", _Ttl, AbortToken);
        var swap = async () => await cache.TryReplaceIfEqualAsync("a", "12345", "1234567", _Ttl, AbortToken);

        // then
        await insert.Should().ThrowAsync<CacheCapacityExceededException>();
        await grow.Should().ThrowAsync<CacheCapacityExceededException>();
        await replace.Should().ThrowAsync<CacheCapacityExceededException>();
        await swap.Should().ThrowAsync<CacheCapacityExceededException>();
        (await cache.GetAsync<string>("a", AbortToken)).Value.Should().Be("12345");
        cache.CurrentMemorySize.Should().Be(9);
    }

    [Fact]
    public async Task should_admit_growth_up_to_the_memory_cap_and_any_shrink()
    {
        // given
        var cache = _CreateSizedCache(maxMemorySize: 10);
        await cache.UpsertAsync("a", "12345", _Ttl, AbortToken);
        await cache.UpsertAsync("b", "1234", _Ttl, AbortToken);

        // when
        await cache.UpsertAsync("a", "123456", _Ttl, AbortToken);
        await cache.UpsertAsync("b", "1", _Ttl, AbortToken);
        await cache.UpsertAsync("c", "123", _Ttl, AbortToken);

        // then
        cache.CurrentMemorySize.Should().Be(10);
    }

    [Fact]
    public async Task should_reap_expired_entries_before_refusing_memory_growth()
    {
        // given
        var cache = _CreateSizedCache(maxMemorySize: 10);
        await cache.UpsertAsync("expired", "123456", TimeSpan.FromMinutes(1), AbortToken);
        await cache.UpsertAsync("live", "1234", _Ttl, AbortToken);
        _timeProvider.Advance(TimeSpan.FromMinutes(1));

        // when
        await cache.UpsertAsync("live", "1234567890", _Ttl, AbortToken);

        // then
        cache.CurrentMemorySize.Should().Be(10);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(1);
    }

    [Fact]
    public async Task should_account_the_items_a_refused_batch_already_stored()
    {
        // given
        var cache = _CreateSizedCache(maxMemorySize: 5);
        var batch = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["a"] = "12",
            ["b"] = "12",
            ["c"] = "12",
        };

        // when
        var act = async () => await cache.UpsertAllAsync(batch, _Ttl, AbortToken);

        // then - no rollback, so the counters must match what stayed
        await act.Should().ThrowAsync<CacheCapacityExceededException>();
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(2);
        cache.CurrentMemorySize.Should().Be(4);
    }

    [Fact]
    public async Task should_not_raise_set_for_a_refused_write()
    {
        // given
        var cache = _CreateCache();
        await _FillAsync(cache);
        await ((CacheEventsHub)cache.Events).DrainAsync(AbortToken);
        var keys = new List<string>();
        using var _ = cache.Events.Set.AddHandler(e => keys.Add(e.Key));

        // when
        var act = async () => await cache.UpsertAsync("refused", 1L, _Ttl, AbortToken);
        await act.Should().ThrowAsync<CacheCapacityExceededException>();
        await cache.UpsertAsync("live-0", 2L, _Ttl, AbortToken);
        await ((CacheEventsHub)cache.Events).DrainAsync(AbortToken);

        // then
        keys.Should().Equal("live-0");
    }

    [Fact]
    public async Task should_admit_exactly_the_cap_when_writers_race_for_the_last_slots()
    {
        // given
        const int maxItems = 50;
        var cache = _CreateCache(new InMemoryCacheOptions { MaxItems = maxItems, CapacityPolicy = _Reject });

        // when
        var admitted = await Task.WhenAll(
            Enumerable
                .Range(0, 1000)
                .Select(i =>
                    Task.Run(
                        async () =>
                        {
                            try
                            {
                                await cache.IncrementAsync($"key-{i}", 1L, _Ttl, AbortToken);
                                return true;
                            }
                            catch (CacheCapacityExceededException)
                            {
                                return false;
                            }
                        },
                        AbortToken
                    )
                )
        );

        // then
        admitted.Count(static x => x).Should().Be(maxItems);
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(maxItems);
    }

    [Fact]
    public async Task should_keep_exact_counters_when_writes_and_removals_race_at_the_ceiling()
    {
        // given - fewer slots than keys, so inserts, refusals, replacements, and removals all interleave
        const int maxItems = 8;
        var cache = _CreateCache(
            new InMemoryCacheOptions
            {
                MaxItems = maxItems,
                MaxMemorySize = 1000,
                SizeCalculator = static value => value is string text ? text.Length : 1,
                CapacityPolicy = _Reject,
            }
        );

        // when
        await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(worker =>
                    Task.Run(
                        async () =>
                        {
                            for (var i = 0; i < 2000; i++)
                            {
                                var key = $"key-{(i + worker) % 16}";

                                try
                                {
                                    switch ((i + worker) % 4)
                                    {
                                        case 0:
                                            await cache.UpsertAsync(key, new string('x', i % 7), _Ttl, AbortToken);
                                            break;
                                        case 1:
                                            await cache.TryReplaceAsync(key, "xxxxx", _Ttl, AbortToken);
                                            break;
                                        case 2:
                                            await cache.RemoveAsync(key, AbortToken);
                                            break;
                                        default:
                                            await cache.TryInsertAsync(key, "xxx", _Ttl, AbortToken);
                                            break;
                                    }
                                }
                                catch (CacheCapacityExceededException)
                                {
                                    // Expected at the ceiling.
                                }

                                var count = await cache.GetCountAsync(cancellationToken: AbortToken);
                                count.Should().BeLessThanOrEqualTo(maxItems);
                            }
                        },
                        AbortToken
                    )
                )
        );

        // then - the size matches what is stored, and exactly the free slots are still admitted
        var stored = await cache.GetByPrefixAsync<string>("key-", AbortToken);
        cache.CurrentMemorySize.Should().Be(stored.Values.Sum(static x => (long)x.Value!.Length));

        for (var i = stored.Count; i < maxItems; i++)
        {
            await cache.UpsertAsync($"fill-{i}", "x", _Ttl, AbortToken);
        }

        var act = async () => await cache.UpsertAsync("overflow", "x", _Ttl, AbortToken);
        await act.Should().ThrowAsync<CacheCapacityExceededException>();
    }

    [Theory]
    [InlineData(null, null, InMemoryCacheCapacityPolicy.RejectNewEntries, "*without a cap*")]
    [InlineData(10, null, (InMemoryCacheCapacityPolicy)42, "*CapacityPolicy*")]
    public async Task should_refuse_a_policy_that_cannot_work(
        int? maxItems,
        long? maxMemorySize,
        InMemoryCacheCapacityPolicy policy,
        string message
    )
    {
        // given
        await using var provider = _BuildNamed(maxItems, maxMemorySize, policy);

        // when
        var act = () => provider.GetRequiredKeyedService<ICache>("limits");

        // then
        act.Should().Throw<OptionsValidationException>().WithMessage(message);
    }

    [Theory]
    [InlineData(10, null)]
    [InlineData(null, 10L)]
    public async Task should_accept_the_reject_policy_with_either_cap(int? maxItems, long? maxMemorySize)
    {
        // given
        await using var provider = _BuildNamed(maxItems, maxMemorySize, _Reject);

        // when
        var cache = provider.GetRequiredKeyedService<ICache>("limits");

        // then
        cache.Should().BeOfType<InMemoryCache>();
    }

    private static InMemoryCacheCapacityPolicy _Reject => InMemoryCacheCapacityPolicy.RejectNewEntries;

    private static ServiceProvider _BuildNamed(int? maxItems, long? maxMemorySize, InMemoryCacheCapacityPolicy policy)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessCaching(setup =>
        {
            setup.UseInMemory();
            setup.AddNamed("limits", instance =>
                instance.UseInMemory(options =>
                {
                    options.MaxItems = maxItems;
                    options.MaxMemorySize = maxMemorySize;
                    options.SizeCalculator = static _ => 1;
                    options.CapacityPolicy = policy;
                })
            );
        });

        return services.BuildServiceProvider();
    }

    private InMemoryCache _CreateCache(InMemoryCacheOptions? options = null)
    {
        var cache = new InMemoryCache(
            _timeProvider,
            options ?? new InMemoryCacheOptions { MaxItems = _MaxItems, CapacityPolicy = _Reject }
        );
        _caches.Add(cache);

        return cache;
    }

    private InMemoryCache _CreateSizedCache(long maxMemorySize)
    {
        return _CreateCache(
            new InMemoryCacheOptions
            {
                MaxMemorySize = maxMemorySize,
                SizeCalculator = static value => ((string)value!).Length,
                CapacityPolicy = _Reject,
            }
        );
    }

    private static async Task _FillAsync(InMemoryCache cache)
    {
        for (var i = 0; i < _MaxItems; i++)
        {
            await cache.IncrementAsync($"live-{i}", 1L, _Ttl, AbortToken);
        }
    }

    private static async Task _WriteAsync(InMemoryCache cache, string write, string key)
    {
        var batch = new Dictionary<string, long>(StringComparer.Ordinal) { [key] = 1 };
        var options = new CacheEntryOptions { Duration = _Ttl };

        _ = write switch
        {
            "upsert" => await cache.UpsertAsync(key, 1L, _Ttl, AbortToken),
            "upsert-entry" => await cache.UpsertEntryAsync(key, 1L, options, AbortToken),
            "try-insert" => await cache.TryInsertAsync(key, 1L, _Ttl, AbortToken),
            "upsert-all" => await cache.UpsertAllAsync(batch, _Ttl, AbortToken) == 1,
            "try-insert-all" => await cache.TryInsertAllAsync(batch, _Ttl, AbortToken) == 1,
            "increment" => await cache.IncrementAsync(key, 1L, _Ttl, AbortToken) == 1,
            "increment-double" => await cache.IncrementAsync(key, 1.5d, _Ttl, AbortToken) > 0,
            "set-if-higher" => await cache.SetIfHigherAsync(key, 1L, _Ttl, AbortToken) == 1,
            "set-if-lower" => await cache.SetIfLowerAsync(key, 1L, _Ttl, AbortToken) == 1,
            "set-add" => await cache.SetAddAsync(key, ["member"], _Ttl, AbortToken) == 1,
            "get-or-add" => (
                await cache.GetOrAddAsync(key, static _ => ValueTask.FromResult(1L), options, AbortToken)
            ).HasValue,
            _ => throw new ArgumentOutOfRangeException(nameof(write), write, message: null),
        };
    }
}
