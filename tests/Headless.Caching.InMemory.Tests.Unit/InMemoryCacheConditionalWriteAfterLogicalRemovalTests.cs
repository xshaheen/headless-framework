// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>
/// A logical clear, tag removal, or expiry leaves the entry resident while every read reports it absent; the
/// conditional writes and the counter and set mutations must agree with those reads instead of with the resident entry,
/// as the Redis provider does.
/// </summary>
public sealed class InMemoryCacheConditionalWriteAfterLogicalRemovalTests : TestBase
{
    private static readonly CacheEntryOptions _FailSafe = new()
    {
        Duration = TimeSpan.FromMinutes(1),
        IsFailSafeEnabled = true,
        FailSafeMaxDuration = TimeSpan.FromMinutes(10),
    };

    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task should_insert_when_the_entry_was_cleared()
    {
        var (cache, key) = await _CreateWithStaleEntryAsync(c => c.ClearAsync(AbortToken).AsTask());
        using var _ = cache;

        var inserted = await cache.TryInsertAsync(key, "fresh", TimeSpan.FromMinutes(5), AbortToken);

        inserted.Should().BeTrue("the cleared entry is absent to every read");
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("fresh");
        (await cache.TryInsertAsync(key, "second", TimeSpan.FromMinutes(5), AbortToken))
            .Should()
            .BeFalse("the inserted entry is live");
    }

    [Fact]
    public async Task should_insert_when_the_entry_was_tag_invalidated()
    {
        var (cache, key) = await _CreateWithStaleEntryAsync(c => c.RemoveByTagAsync("t", AbortToken).AsTask());
        using var _ = cache;

        (await cache.TryInsertAsync(key, "fresh", TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("fresh");
    }

    [Fact]
    public async Task should_insert_when_the_entry_is_logically_expired_inside_its_reserve()
    {
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var key = Faker.Random.AlphaNumeric(10);
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult<string?>("old"), _FailSafe, AbortToken);
        (await cache.ExpireAsync(key, AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();

        (await cache.TryInsertAsync(key, "fresh", TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("fresh");
    }

    [Fact]
    public async Task should_not_replace_if_equal_when_the_entry_was_cleared()
    {
        var (cache, key) = await _CreateWithStaleEntryAsync(c => c.ClearAsync(AbortToken).AsTask());
        using var _ = cache;

        var replaced = await cache.TryReplaceIfEqualAsync(key, "old", "new", TimeSpan.FromMinutes(5), AbortToken);

        replaced.Should().BeFalse("no read sees the expected value any more");
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_remove_if_equal_when_the_entry_was_tag_invalidated()
    {
        var (cache, key) = await _CreateWithStaleEntryAsync(c => c.RemoveByTagAsync("t", AbortToken).AsTask());
        using var _ = cache;

        (await cache.RemoveIfEqualAsync(key, "old", AbortToken)).Should().BeFalse();
    }

    [Fact]
    public async Task should_not_replace_when_the_entry_was_cleared()
    {
        var (cache, key) = await _CreateWithStaleEntryAsync(c => c.ClearAsync(AbortToken).AsTask());
        using var _ = cache;

        (await cache.TryReplaceAsync(key, "new", TimeSpan.FromMinutes(5), AbortToken)).Should().BeFalse();
        (await cache.GetAsync<string>(key, AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_start_a_counter_over_when_the_entry_was_tag_invalidated()
    {
        var (cache, key) = await _CreateWithStaleEntryAsync(c => c.RemoveByTagAsync("t", AbortToken).AsTask(), 5L);
        using var _ = cache;

        (await cache.IncrementAsync(key, 1L, TimeSpan.FromMinutes(5), AbortToken)).Should().Be(1);
        (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(1);
    }

    [Fact]
    public async Task should_start_a_counter_over_when_the_entry_is_logically_expired_inside_its_reserve()
    {
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var key = Faker.Random.AlphaNumeric(10);
        await cache.GetOrAddAsync(key, _ => ValueTask.FromResult(5L), _FailSafe, AbortToken);
        (await cache.ExpireAsync(key, AbortToken)).Should().BeTrue();

        (await cache.IncrementAsync(key, 1L, TimeSpan.FromMinutes(5), AbortToken)).Should().Be(1);
        (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(1);
    }

    [Fact]
    public async Task should_start_a_set_when_the_entry_was_tag_invalidated()
    {
        var (cache, key) = await _CreateWithStaleEntryAsync(c => c.RemoveByTagAsync("t", AbortToken).AsTask());
        using var _ = cache;

        (await cache.SetAddAsync(key, ["fresh"], TimeSpan.FromMinutes(5), AbortToken)).Should().Be(1);
        (await cache.GetSetAsync<string>(key, cancellationToken: AbortToken)).Value.Should().Equal("fresh");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_hide_a_changed_set_when_a_clear_lands_during_the_change(bool adds)
    {
        // given - the cache measures the changed set after it found the old one live, so the clear lands in between
        InMemoryCache? cache = null;
        using var _ = cache = new InMemoryCache(
            _timeProvider,
            new InMemoryCacheOptions
            {
                MaxMemorySize = 100,
                SizeCalculator = value =>
                {
                    if (value is ICollection { Count: 2 })
                    {
                        _timeProvider.Advance(TimeSpan.FromSeconds(1));
                        cache!.SeedClearMarker(_timeProvider.GetUtcNow());
                    }

                    return 1;
                },
            }
        );
        var key = Faker.Random.AlphaNumeric(10);
        var expiration = TimeSpan.FromMinutes(5);
        string[] members = adds ? ["first"] : ["first", "second", "third"];
        await cache.SetAddAsync(key, members, expiration, AbortToken);

        // when
        var changed = adds
            ? await cache.SetAddAsync(key, ["second"], expiration, AbortToken)
            : await cache.SetRemoveAsync(key, ["third"], expiration, AbortToken);

        // then
        changed.Should().Be(1);
        (await cache.GetSetAsync<string>(key, cancellationToken: AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_keep_the_members_written_after_a_clear_when_an_older_add_ends_last()
    {
        // given - the older add read its clock before it enumerates its members
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var key = Faker.Random.AlphaNumeric(10);
        var expiration = TimeSpan.FromMinutes(5);
        var newerAdd = Task.FromResult(0L);

        IEnumerable<string> enumerateDuringAClear()
        {
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
            cache.SeedClearMarker(_timeProvider.GetUtcNow());
            _timeProvider.Advance(TimeSpan.FromSeconds(1));
            newerAdd = cache.SetAddAsync(key, ["newer"], expiration, AbortToken).AsTask();
            yield return "older";
        }

        // when
        await cache.SetAddAsync(key, enumerateDuringAClear(), expiration, AbortToken);

        // then
        (await newerAdd).Should().Be(1);
        var members = await cache.GetSetAsync<string>(key, cancellationToken: AbortToken);
        members.Value.Should().BeEquivalentTo("newer", "older");
    }

    [Fact]
    public async Task should_keep_the_count_written_after_a_clear_when_an_older_increment_ends_last()
    {
        // given - the cache measures the older increment's counter after that increment read its clock
        InMemoryCache? cache = null;
        var key = Faker.Random.AlphaNumeric(10);
        var expiration = TimeSpan.FromMinutes(5);
        Task<long>? newerIncrement = null;
        using var _ = cache = new InMemoryCache(
            _timeProvider,
            new InMemoryCacheOptions
            {
                MaxMemorySize = 100,
                SizeCalculator = _ =>
                {
                    if (newerIncrement is null)
                    {
                        newerIncrement = Task.FromResult(0L);
                        _timeProvider.Advance(TimeSpan.FromSeconds(1));
                        cache!.SeedClearMarker(_timeProvider.GetUtcNow());
                        _timeProvider.Advance(TimeSpan.FromSeconds(1));
                        newerIncrement = cache.IncrementAsync(key, 1L, expiration, AbortToken).AsTask();
                    }

                    return 1;
                },
            }
        );

        // when
        var olderCount = await cache.IncrementAsync(key, 1L, expiration, AbortToken);

        // then
        (await newerIncrement!).Should().Be(1);
        olderCount.Should().Be(2);
        (await cache.GetAsync<long>(key, AbortToken)).Value.Should().Be(2);
    }

    // A clear that lands right after a call read its clock looks the same as one from a host whose clock runs ahead.
    [Fact]
    public async Task should_keep_counting_and_adding_when_the_clear_is_ahead_of_the_clock()
    {
        // given
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var counterKey = Faker.Random.AlphaNumeric(10);
        var setKey = Faker.Random.AlphaNumeric(11);
        var expiration = TimeSpan.FromMinutes(5);
        await cache.IncrementAsync(counterKey, 5L, expiration, AbortToken);
        await cache.SetAddAsync(setKey, ["before"], expiration, AbortToken);
        cache.SeedClearMarker(_timeProvider.GetUtcNow() + TimeSpan.FromSeconds(30));

        // when
        var firstCount = await cache.IncrementAsync(counterKey, 1L, expiration, AbortToken);
        var secondCount = await cache.IncrementAsync(counterKey, 1L, expiration, AbortToken);
        await cache.SetAddAsync(setKey, ["first"], expiration, AbortToken);
        await cache.SetAddAsync(setKey, ["second"], expiration, AbortToken);

        // then
        firstCount.Should().Be(1);
        secondCount.Should().Be(2);
        (await cache.GetAsync<long>(counterKey, AbortToken)).Value.Should().Be(2);
        var members = await cache.GetSetAsync<string>(setKey, cancellationToken: AbortToken);
        members.Value.Should().BeEquivalentTo("first", "second");
    }

    [Fact]
    public async Task should_report_no_removed_member_when_another_value_replaces_the_set_during_the_removal()
    {
        // given - the cache measures the smaller set before it stores it, so the other write gets there first
        InMemoryCache? cache = null;
        var key = Faker.Random.AlphaNumeric(10);
        var expiration = TimeSpan.FromMinutes(5);
        using var _ = cache = new InMemoryCache(
            _timeProvider,
            new InMemoryCacheOptions
            {
                MaxMemorySize = 100,
                SizeCalculator = value =>
                {
                    if (value is ICollection { Count: 1 })
                    {
                        cache!.UpsertAsync(key, "other", expiration, AbortToken).AsTask().IsCompleted.Should().BeTrue();
                    }

                    return 1;
                },
            }
        );
        await cache.SetAddAsync(key, ["first", "second"], expiration, AbortToken);

        // when
        var removed = await cache.SetRemoveAsync(key, ["second"], expiration, AbortToken);

        // then
        removed.Should().Be(0);
        (await cache.GetAsync<string>(key, AbortToken)).Value.Should().Be("other");
    }

    [Fact]
    public async Task should_compare_and_swap_when_the_entry_is_live()
    {
        using var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertAsync(key, "old", TimeSpan.FromMinutes(5), AbortToken);

        (await cache.TryInsertAsync(key, "other", TimeSpan.FromMinutes(5), AbortToken)).Should().BeFalse();
        (await cache.TryReplaceIfEqualAsync(key, "old", "new", TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        (await cache.TryReplaceAsync(key, "newer", TimeSpan.FromMinutes(5), AbortToken)).Should().BeTrue();
        (await cache.RemoveIfEqualAsync(key, "newer", AbortToken)).Should().BeTrue();
    }

    private Task<(InMemoryCache Cache, string Key)> _CreateWithStaleEntryAsync(Func<InMemoryCache, Task> invalidate)
    {
        return _CreateWithStaleEntryAsync(invalidate, "old");
    }

    private async Task<(InMemoryCache Cache, string Key)> _CreateWithStaleEntryAsync<T>(
        Func<InMemoryCache, Task> invalidate,
        T value
    )
    {
        var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        var key = Faker.Random.AlphaNumeric(10);
        await cache.UpsertEntryAsync(
            key,
            value,
            new CacheEntryOptions { Duration = TimeSpan.FromMinutes(5), Tags = ["t"] },
            AbortToken
        );

        // A marker invalidates only entries born strictly before it.
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        await invalidate(cache);

        (await cache.GetAsync<T>(key, AbortToken)).HasValue.Should().BeFalse("the entry is logically removed");
        (await cache.GetCountAsync(cancellationToken: AbortToken)).Should().Be(1, "the entry is still resident");

        return (cache, key);
    }
}
