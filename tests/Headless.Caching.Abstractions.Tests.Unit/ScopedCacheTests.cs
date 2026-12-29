// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class ScopedCacheTests : TestBase
{
    private static readonly TimeSpan _DefaultExpiration = TimeSpan.FromMinutes(5);
    private readonly FakeTimeProvider _timeProvider = new();
    private string _currentScope = "scope-a";

    private ScopedCache<string> _CreateSut()
    {
        var cache = new InMemoryCache(_timeProvider, new InMemoryCacheOptions());
        return new ScopedCache<string>(cache, () => _currentScope);
    }

    [Fact]
    public async Task should_isolate_cache_entries_by_scope()
    {
        // given
        var sut = _CreateSut();

        _currentScope = "scope-a";
        await sut.UpsertAsync("key", "value-a", _DefaultExpiration, AbortToken);

        _currentScope = "scope-b";
        await sut.UpsertAsync("key", "value-b", _DefaultExpiration, AbortToken);

        // when / then
        _currentScope = "scope-a";
        var resultA = await sut.GetAsync("key", AbortToken);
        resultA.HasValue.Should().BeTrue();
        resultA.Value.Should().Be("value-a");

        _currentScope = "scope-b";
        var resultB = await sut.GetAsync("key", AbortToken);
        resultB.HasValue.Should().BeTrue();
        resultB.Value.Should().Be("value-b");
    }

    [Fact]
    public async Task should_not_find_key_from_different_scope()
    {
        // given
        var sut = _CreateSut();

        _currentScope = "scope-a";
        await sut.UpsertAsync("key", "value", _DefaultExpiration, AbortToken);

        // when
        _currentScope = "scope-b";
        var result = await sut.GetAsync("key", AbortToken);

        // then
        result.HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_remove_only_for_current_scope()
    {
        // given
        var sut = _CreateSut();

        _currentScope = "scope-a";
        await sut.UpsertAsync("key", "value-a", _DefaultExpiration, AbortToken);

        _currentScope = "scope-b";
        await sut.UpsertAsync("key", "value-b", _DefaultExpiration, AbortToken);

        // when — remove from scope-a
        _currentScope = "scope-a";
        await sut.RemoveAsync("key", AbortToken);

        // then — scope-b unaffected
        _currentScope = "scope-a";
        var resultA = await sut.GetAsync("key", AbortToken);
        resultA.HasValue.Should().BeFalse();

        _currentScope = "scope-b";
        var resultB = await sut.GetAsync("key", AbortToken);
        resultB.HasValue.Should().BeTrue();
        resultB.Value.Should().Be("value-b");
    }

    [Fact]
    public async Task should_scope_get_all_and_unscope_returned_keys()
    {
        // given
        var sut = _CreateSut();

        _currentScope = "scope-a";
        await sut.UpsertAsync("key1", "a1", _DefaultExpiration, AbortToken);
        await sut.UpsertAsync("key2", "a2", _DefaultExpiration, AbortToken);

        // when
        var result = await sut.GetAllAsync(["key1", "key2"], AbortToken);

        // then — returned keys are unscoped
        result.Should().ContainKey("key1");
        result.Should().ContainKey("key2");
        result["key1"].Value.Should().Be("a1");
        result["key2"].Value.Should().Be("a2");
    }

    [Fact]
    public async Task should_read_the_scope_once_per_multi_key_call_and_keep_the_key_layout()
    {
        // given
        var inner = Substitute.For<ICache>();
        inner
            .GetAllAsync<string>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, CacheValue<string>>(StringComparer.Ordinal));
        var scopeReads = 0;
        var sut = new ScopedCache<string>(inner, () =>
        {
            scopeReads++;
            return "t:tenant-1";
        });

        // when
        await sut.GetAllAsync(["key1", "key2", "key3"], AbortToken);
        await sut.UpsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["key1"] = "v1", ["key2"] = "v2" },
            _DefaultExpiration,
            AbortToken
        );
        await sut.RemoveAllAsync(["key1", "key2"], AbortToken);

        // then
        scopeReads.Should().Be(3);
        await inner
            .Received(1)
            .GetAllAsync<string>(
                Arg.Is<IEnumerable<string>>(keys =>
                    keys.SequenceEqual(new[] { "t:tenant-1:key1", "t:tenant-1:key2", "t:tenant-1:key3" })
                ),
                AbortToken
            );
        await inner
            .Received(1)
            .UpsertAllAsync(
                Arg.Is<IDictionary<string, string>>(values =>
                    values
                        .Keys.Order(StringComparer.Ordinal)
                        .SequenceEqual(new[] { "t:tenant-1:key1", "t:tenant-1:key2" })
                ),
                _DefaultExpiration,
                AbortToken
            );
        await inner
            .Received(1)
            .RemoveAllAsync(
                Arg.Is<IEnumerable<string>>(keys => keys.SequenceEqual(new[] { "t:tenant-1:key1", "t:tenant-1:key2" })),
                AbortToken
            );
    }

    [Fact]
    public async Task should_scope_upsert_all()
    {
        // given
        var sut = _CreateSut();
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["key1"] = "val1", ["key2"] = "val2" };

        _currentScope = "scope-a";
        await sut.UpsertAllAsync(values, _DefaultExpiration, AbortToken);

        // when — different scope sees nothing
        _currentScope = "scope-b";
        var result = await sut.GetAllAsync(["key1", "key2"], AbortToken);

        // then
        result["key1"].HasValue.Should().BeFalse();
        result["key2"].HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_scope_try_insert_all()
    {
        // given
        var sut = _CreateSut();
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["key1"] = "val1", ["key2"] = "val2" };

        _currentScope = "scope-a";
        var insertedA = await sut.TryInsertAllAsync(values, _DefaultExpiration, AbortToken);

        // when — different scope inserts independently; same scope does not overwrite
        _currentScope = "scope-b";
        var insertedB = await sut.TryInsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["key1"] = "other1" },
            _DefaultExpiration,
            AbortToken
        );
        _currentScope = "scope-a";
        var duplicateA = await sut.TryInsertAllAsync(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["key1"] = "overwrite", ["key3"] = "val3" },
            _DefaultExpiration,
            AbortToken
        );

        // then
        insertedA.Should().Be(2);
        insertedB.Should().Be(1);
        duplicateA.Should().Be(1);
        (await sut.GetAsync("key1", AbortToken)).Value.Should().Be("val1");
        (await sut.GetAsync("key3", AbortToken)).Value.Should().Be("val3");

        _currentScope = "scope-b";
        (await sut.GetAsync("key1", AbortToken)).Value.Should().Be("other1");
        (await sut.GetAsync("key2", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_scope_remove_by_prefix()
    {
        // given
        var sut = _CreateSut();

        _currentScope = "scope-a";
        await sut.UpsertAsync("perm:read", "a", _DefaultExpiration, AbortToken);
        await sut.UpsertAsync("perm:write", "a", _DefaultExpiration, AbortToken);

        _currentScope = "scope-b";
        await sut.UpsertAsync("perm:read", "b", _DefaultExpiration, AbortToken);

        // when — remove by prefix for scope-a only
        _currentScope = "scope-a";
        await sut.RemoveByPrefixAsync("perm:", AbortToken);

        // then
        _currentScope = "scope-a";
        (await sut.GetAsync("perm:read", AbortToken)).HasValue.Should().BeFalse();

        _currentScope = "scope-b";
        (await sut.GetAsync("perm:read", AbortToken)).HasValue.Should().BeTrue();
    }

    [Fact]
    public async Task should_scope_get_by_prefix_and_unscope_returned_keys()
    {
        // given
        var sut = _CreateSut();

        _currentScope = "scope-a";
        await sut.UpsertAsync("ns:key1", "a1", _DefaultExpiration, AbortToken);
        await sut.UpsertAsync("ns:key2", "a2", _DefaultExpiration, AbortToken);
        await sut.UpsertAsync("other:key", "ax", _DefaultExpiration, AbortToken);

        // when
        var result = await sut.GetByPrefixAsync("ns:", AbortToken);

        // then — returned keys are unscoped
        result.Should().HaveCount(2);
        result.Should().ContainKey("ns:key1");
        result.Should().ContainKey("ns:key2");
    }

    [Fact]
    public async Task should_scope_key_for_options_based_upsert()
    {
        // given
        var sut = _CreateSut();
        var options = new CacheEntryOptions { Duration = _DefaultExpiration };

        _currentScope = "scope-a";
        await sut.UpsertEntryAsync("key", "value-a", options, AbortToken);

        // when / then — only the writing scope sees the entry
        var resultA = await sut.GetAsync("key", AbortToken);
        resultA.HasValue.Should().BeTrue();
        resultA.Value.Should().Be("value-a");

        _currentScope = "scope-b";
        (await sut.GetAsync("key", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_scope_paged_and_full_set_reads()
    {
        // given
        var sut = _CreateSut();

        _currentScope = "scope-a";
        await sut.SetAddAsync("key", ["a", "b", "c"], _DefaultExpiration, AbortToken);

        // when
        var page = await sut.GetSetAsync("key", pageSize: 2, cancellationToken: AbortToken);
        var all = await sut.GetAllSetMembersAsync("key", AbortToken);

        _currentScope = "scope-b";
        var otherPage = await sut.GetSetAsync("key", cancellationToken: AbortToken);
        var otherAll = await sut.GetAllSetMembersAsync("key", AbortToken);

        // then
        page.Value.Should().HaveCount(2);
        all.Value.Should().BeEquivalentTo("a", "b", "c");
        otherPage.HasValue.Should().BeFalse();
        otherAll.HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_scope_key_for_refresh()
    {
        // given
        var sut = _CreateSut();
        var options = new CacheEntryOptions
        {
            Duration = TimeSpan.FromSeconds(2),
            SlidingExpiration = TimeSpan.FromMilliseconds(400),
        };

        _currentScope = "scope-a";
        await sut.UpsertEntryAsync("key", "value-a", options, AbortToken);

        _currentScope = "scope-b";
        await sut.UpsertEntryAsync("key", "value-b", options, AbortToken);

        // when
        _timeProvider.Advance(TimeSpan.FromMilliseconds(300));
        _currentScope = "scope-a";
        await sut.RefreshAsync("key", AbortToken);

        // then
        _timeProvider.Advance(TimeSpan.FromMilliseconds(200));

        _currentScope = "scope-a";
        var resultA = await sut.GetAsync("key", AbortToken);
        resultA.HasValue.Should().BeTrue();
        resultA.Value.Should().Be("value-a");

        _currentScope = "scope-b";
        var resultB = await sut.GetAsync("key", AbortToken);
        resultB.HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_scope_tags_for_remove_by_tag()
    {
        // given — tags are documented as NOT scope-isolated: only keys are scoped
        var sut = _CreateSut();
        var options = new CacheEntryOptions { Duration = _DefaultExpiration, Tags = ["shared-tag"] };

        _currentScope = "scope-a";
        await sut.UpsertEntryAsync("key", "value-a", options, AbortToken);

        _currentScope = "scope-b";
        await sut.UpsertEntryAsync("key", "value-b", options, AbortToken);

        // when — invalidating from scope-b logically takes down BOTH scopes' tagged entries
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await sut.RemoveByTagAsync("shared-tag", AbortToken);

        // then
        (await sut.GetAsync("key", AbortToken)).HasValue.Should().BeFalse();

        _currentScope = "scope-a";
        (await sut.GetAsync("key", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_scope_clear_async()
    {
        // given — like FlushAsync, ClearAsync is documented as NOT scope-isolated.
        var sut = _CreateSut();
        var options = new CacheEntryOptions { Duration = _DefaultExpiration };

        _currentScope = "scope-a";
        await sut.UpsertEntryAsync("key", "value-a", options, AbortToken);

        _currentScope = "scope-b";
        await sut.UpsertEntryAsync("key", "value-b", options, AbortToken);

        // when — clearing from scope-b logically clears BOTH scopes
        _timeProvider.Advance(TimeSpan.FromMilliseconds(10));
        await sut.ClearAsync(AbortToken);

        // then
        (await sut.GetAsync("key", AbortToken)).HasValue.Should().BeFalse();

        _currentScope = "scope-a";
        (await sut.GetAsync("key", AbortToken)).HasValue.Should().BeFalse();
    }

    [Fact]
    public async Task should_reject_empty_or_null_keys_on_bulk_operations()
    {
        // given
        var inner = Substitute.For<ICache>();
        var sut = new ScopedCache<string>(inner, () => _currentScope);

        // when / then
        await FluentActions
            .Awaiting(async () =>
                await sut.UpsertAllAsync(
                    new Dictionary<string, string>(StringComparer.Ordinal) { [""] = "v" },
                    _DefaultExpiration,
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentException>();
        await FluentActions
            .Awaiting(async () =>
                await sut.TryInsertAllAsync(
                    new Dictionary<string, string>(StringComparer.Ordinal) { [""] = "v" },
                    _DefaultExpiration,
                    AbortToken
                )
            )
            .Should()
            .ThrowAsync<ArgumentException>();
        await FluentActions
            .Awaiting(async () => await sut.GetAllAsync([""], AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
        await FluentActions
            .Awaiting(async () => await sut.GetAllAsync([null!], AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Awaiting(async () => await sut.RemoveAllAsync([""], AbortToken))
            .Should()
            .ThrowAsync<ArgumentException>();
        await FluentActions
            .Awaiting(async () => await sut.RemoveAllAsync([null!], AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();

        await inner
            .DidNotReceiveWithAnyArgs()
            .UpsertAllAsync(default(IDictionary<string, string>)!, default, AbortToken);
        await inner
            .DidNotReceiveWithAnyArgs()
            .TryInsertAllAsync(default(IDictionary<string, string>)!, default, AbortToken);
        await inner.DidNotReceiveWithAnyArgs().GetAllAsync<string>(default!, AbortToken);
        await inner.DidNotReceiveWithAnyArgs().RemoveAllAsync(default!, AbortToken);
    }

    [Fact]
    public async Task should_reject_null_prefix_on_prefix_operations_while_allowing_empty_prefix()
    {
        // given
        var inner = Substitute.For<ICache>();
        var sut = new ScopedCache<string>(inner, () => _currentScope);

        // when / then — null prefix is refused before touching the underlying store
        await FluentActions
            .Awaiting(async () => await sut.GetByPrefixAsync(null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Awaiting(async () => await sut.RemoveByPrefixAsync(null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();
        await FluentActions
            .Awaiting(async () => await sut.GetAllKeysByPrefixAsync(null!, AbortToken))
            .Should()
            .ThrowAsync<ArgumentNullException>();

        await inner.DidNotReceiveWithAnyArgs().GetByPrefixAsync<string>(default!, AbortToken);
        await inner.DidNotReceiveWithAnyArgs().RemoveByPrefixAsync(default!, AbortToken);
        await inner.DidNotReceiveWithAnyArgs().GetAllKeysByPrefixAsync(default!, AbortToken);

        // and empty prefix remains allowed to target the whole scope
        var realSut = _CreateSut();
        _currentScope = "scope-a";
        await realSut.UpsertAsync("k1", "v1", _DefaultExpiration, AbortToken);
        _currentScope = "scope-b";
        await realSut.UpsertAsync("k1", "v2", _DefaultExpiration, AbortToken);

        _currentScope = "scope-a";
        var removed = await realSut.RemoveByPrefixAsync("", AbortToken);
        removed.Should().Be(1);
        (await realSut.GetAsync("k1", AbortToken)).HasValue.Should().BeFalse();

        _currentScope = "scope-b";
        (await realSut.GetAsync("k1", AbortToken)).Value.Should().Be("v2");
    }
}
