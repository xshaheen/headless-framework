// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.Extensions;

namespace Tests;

/// <summary>The typed members over the two cache interfaces. The conformance suite proves them on each provider.</summary>
public sealed class CacheEntryExtensionsTests : TestBase
{
    private static readonly TimeSpan _Expiration = TimeSpan.FromMinutes(5);
    private static readonly CacheEntryOptions _Options = new() { Duration = _Expiration };
    private static readonly CacheEntry<int, string> _Orders = new("orders");
    private static readonly CacheEntry<string> _Latest = new("latest");
    private static readonly CacheEntry<int, long> _Visits = new("visits");
    private static readonly CacheEntry<long> _Total = new("total");
    private static readonly CacheEntry<int, double> _Scores = new("scores");
    private static readonly CacheEntry<double> _Best = new("best");

    private readonly InMemoryCache _cache = new(new FakeTimeProvider(), new InMemoryCacheOptions());

    protected override async ValueTask DisposeAsyncCore()
    {
        _cache.Dispose();
        await base.DisposeAsyncCore();
    }

    [Fact]
    public async Task should_reach_the_string_entry_through_every_untyped_cache_member()
    {
        ICache cache = _cache;

        (await cache.UpsertAsync(_Orders, 1, "a", _Expiration, AbortToken)).Should().BeTrue();
        (await cache.GetAsync<string>("orders:1", AbortToken)).Value.Should().Be("a");
        (await cache.GetAsync(_Orders, 1, AbortToken)).Value.Should().Be("a");
        (await cache.ExistsAsync(_Orders, 1, AbortToken)).Should().BeTrue();
        (await cache.GetExpirationAsync(_Orders, 1, AbortToken)).Should().Be(_Expiration);
        (await cache.TryInsertAsync(_Orders, 1, "b", _Expiration, AbortToken)).Should().BeFalse();
        (await cache.TryReplaceAsync(_Orders, 1, "b", _Expiration, AbortToken)).Should().BeTrue();
        (await cache.TryReplaceIfEqualAsync(_Orders, 1, "b", "c", _Expiration, AbortToken)).Should().BeTrue();
        (await cache.GetOrAddAsync(_Orders, 1, _ => new ValueTask<string?>("d"), _Options, AbortToken))
            .Value.Should()
            .Be("c");
        (await cache.RemoveIfEqualAsync(_Orders, 1, "x", AbortToken)).Should().BeFalse();
        (await cache.RemoveAsync(_Orders, 1, AbortToken)).Should().BeTrue();
        (await cache.GetOrAddAsync(_Orders, 1, _ => new ValueTask<string?>("d"), _Options, AbortToken))
            .Value.Should()
            .Be("d");
        (await cache.GetAsync<string>("orders:1", AbortToken)).Value.Should().Be("d");

        await cache.UpsertAsync(_Latest, "z", _Expiration, AbortToken);
        (await cache.GetAsync<string>("latest", AbortToken)).Value.Should().Be("z");
        (await cache.GetAsync(_Latest, AbortToken)).Value.Should().Be("z");
        (await cache.RemoveAsync(_Latest, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_reach_the_string_entry_through_the_typed_cache()
    {
        ICache<string> cache = new Cache<string>(_cache);

        await cache.UpsertAsync(_Orders, 1, "a", _Expiration, AbortToken);
        await cache.UpsertAsync(_Latest, "z", _Expiration, AbortToken);

        (await _cache.GetAsync<string>("orders:1", AbortToken)).Value.Should().Be("a");
        (await _cache.GetAsync<string>("latest", AbortToken)).Value.Should().Be("z");
        (await cache.GetAsync(_Orders, 1, AbortToken)).Value.Should().Be("a");
        (await cache.GetAsync(_Latest, AbortToken)).Value.Should().Be("z");
    }

    [Fact]
    public async Task should_count_in_the_number_type_the_entry_declares()
    {
        (await _cache.IncrementAsync(_Visits, 1, 2L, _Expiration, AbortToken)).Should().Be(2);
        (await _cache.SetIfHigherAsync(_Visits, 1, 5L, _Expiration, AbortToken)).Should().Be(3);
        (await _cache.SetIfLowerAsync(_Visits, 1, 1L, _Expiration, AbortToken)).Should().Be(4);
        (await _cache.GetAsync<long>("visits:1", AbortToken)).Value.Should().Be(1);

        (await _cache.IncrementAsync(_Total, 2L, _Expiration, AbortToken)).Should().Be(2);
        (await _cache.IncrementAsync(_Scores, 1, 1.5, _Expiration, AbortToken)).Should().Be(1.5);
        (await _cache.IncrementAsync(_Best, 2.5, _Expiration, AbortToken)).Should().Be(2.5);
    }

    [Fact]
    public async Task should_return_a_set_of_entries_by_the_keys_the_caller_gave()
    {
        ICache cache = _cache;

        (
            await cache.UpsertAllAsync(
                _Orders,
                new Dictionary<int, string> { [1] = "a", [2] = "b" },
                _Expiration,
                AbortToken
            )
        )
            .Should()
            .Be(2);

        var found = await cache.GetAllAsync(_Orders, [1, 2, 3], AbortToken);

        found[1].Value.Should().Be("a");
        found[2].Value.Should().Be("b");
        (found.TryGetValue(3, out var missing) && missing.HasValue).Should().BeFalse();
        (await cache.RemoveAllAsync(_Orders, [1, 2], AbortToken)).Should().Be(2);
    }

    [Fact]
    public async Task should_stay_inside_the_scope_of_a_scoped_cache()
    {
        // given
        var scope = "tenant-a";
        ICache<string> cache = new ScopedCache<string>(_cache, () => scope);

        // when
        await cache.UpsertAsync(_Orders, 1, "a", _Expiration, AbortToken);
        await cache.UpsertAllAsync(_Orders, new Dictionary<int, string> { [2] = "b" }, _Expiration, AbortToken);
        var own = await cache.GetAllAsync(_Orders, [1, 2], AbortToken);

        // then
        own[1].Value.Should().Be("a");
        own[2].Value.Should().Be("b");
        (await _cache.GetAsync<string>("tenant-a:orders:1", AbortToken)).Value.Should().Be("a");

        scope = "tenant-b";
        (await cache.GetAsync(_Orders, 1, AbortToken)).HasValue.Should().BeFalse();
        (await cache.GetAllAsync(_Orders, [1, 2], AbortToken)).Values.Should().NotContain(value => value.HasValue);
    }

    [Fact]
    public async Task should_read_expirations_by_the_keys_that_were_passed()
    {
        var remote = Substitute.For<IRemoteCache>();
        var stored = new CacheValueWithExpiration<string>(new CacheValue<string>("a", hasValue: true), _Expiration);

        remote
            .GetAllWithExpirationAsync<string>(
                Arg.Is<IEnumerable<string>>(keys => keys.SequenceEqual(new[] { "orders:1", "orders:2" })),
                AbortToken
            )
            .Returns(new Dictionary<string, CacheValueWithExpiration<string>> { ["orders:1"] = stored });

        var found = await remote.GetAllWithExpirationAsync(_Orders, [1, 2], AbortToken);

        found
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(new KeyValuePair<int, CacheValueWithExpiration<string>>(1, stored));
    }

    [Fact]
    public async Task should_refuse_a_null_entry()
    {
        ICache cache = _cache;

        await FluentActions
            .Awaiting(() => cache.GetAsync((CacheEntry<int, string>)null!, 1, AbortToken).AsTask())
            .Should()
            .ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public Task should_check_the_cache_before_anything_else_in_every_member()
    {
        return ExtensionMembers.ShouldCheckTheReceiverFirstAsync(typeof(CacheEntryExtensions));
    }

    [Fact]
    public Task should_pass_the_formed_key_and_every_argument_to_the_string_member()
    {
        return ExtensionMembers.ShouldForwardToTheStringMemberAsync(
            ExtensionMembers.Of(typeof(CacheEntryExtensions)),
            type =>
            {
                var cache = Substitute.For([type], []);
                cache.ReturnsForAll(
                    ValueTask.FromResult<IDictionary<string, CacheValue<string>>>(
                        new Dictionary<string, CacheValue<string>>(StringComparer.Ordinal)
                    )
                );
                cache.ReturnsForAll(
                    ValueTask.FromResult<IDictionary<string, CacheValueWithExpiration<string>>>(
                        new Dictionary<string, CacheValueWithExpiration<string>>(StringComparer.Ordinal)
                    )
                );

                // The members that take no options read these.
                if (cache is ICache untyped)
                {
                    untyped.DefaultEntryOptions.Returns(_Options);
                }
                else if (cache is ICache<string> typed)
                {
                    typed.DefaultEntryOptions.Returns(_Options);
                }

                return cache;
            },
            AbortToken
        );
    }
}
