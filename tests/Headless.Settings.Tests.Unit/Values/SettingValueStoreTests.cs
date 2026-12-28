// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless;
using Headless.Caching;
using Headless.Settings;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;

namespace Tests.Values;

public sealed class SettingValueStoreTests : TestBase
{
    private readonly ISettingValueRecordRepository _repository = Substitute.For<ISettingValueRecordRepository>();
    private readonly ISettingDefinitionManager _definitionManager = Substitute.For<ISettingDefinitionManager>();
    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();
    private readonly ICache<SettingValueCacheItem> _cache = Substitute.For<ICache<SettingValueCacheItem>>();
    private readonly SettingValueStore _sut;

    public SettingValueStoreTests()
    {
        // A write reads the written names back after its save and inserts them into an empty cache; a test that cares
        // what the repository holds then overrides the read-back.
        _repository
            .GetListAsync(
                Arg.Any<HashSet<string>>(),
                Arg.Any<string>(),
                Arg.Any<string?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns([]);
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
                ValueTask.FromResult<IDictionary<string, CacheValue<SettingValueCacheItem>>>(
                    new Dictionary<string, CacheValue<SettingValueCacheItem>>(StringComparer.Ordinal)
                )
            );
        _cache
            .TryInsertAllAsync(
                Arg.Any<IDictionary<string, SettingValueCacheItem>>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call => ValueTask.FromResult(call.ArgAt<IDictionary<string, SettingValueCacheItem>>(0).Count));

        var options = Options.Create(new SettingManagementOptions { ValueCacheExpiration = TimeSpan.FromHours(5) });
        _sut = new SettingValueStore(
            _repository,
            _definitionManager,
            _guidGenerator,
            _cache,
            options,
            NullLogger<SettingValueStore>.Instance
        );
    }

    [Fact]
    public async Task should_plan_no_data_writes_for_an_unchanged_versioned_group()
    {
        var stored = new SettingValueRecord(Guid.NewGuid(), "Theme", "Dark", "Tenant", "t1");
        _repository.GetListAsync(Arg.Any<HashSet<string>>(), "Tenant", "t1", AbortToken).Returns([stored]);
        var version = SettingValueVersion.Compute("Tenant", "t1", ["Theme"], [stored]);
        _repository
            .SaveIfVersionAsync(
                Arg.Any<HashSet<string>>(),
                "Tenant",
                "t1",
                version,
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows => rows.Count == 0),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows => rows.Count == 0),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows => rows.Count == 0),
                AbortToken
            )
            .Returns(version);

        var result = await _sut.SetAllVersionedAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Theme"] = "Dark" },
            "Tenant",
            "t1",
            version,
            AbortToken
        );

        result.Should().Be(version);
        await _repository
            .Received(1)
            .SaveIfVersionAsync(
                Arg.Any<HashSet<string>>(),
                "Tenant",
                "t1",
                version,
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows => rows.Count == 0),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows => rows.Count == 0),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows => rows.Count == 0),
                AbortToken
            );
    }

    [Fact]
    public async Task should_return_the_version_and_drop_the_entry_when_the_cache_fails_after_a_versioned_save()
    {
        // given a save that commits and a cache that then rejects the refresh
        var version = SettingValueVersion.Compute("Tenant", "t1", ["Theme"], []);
        _repository
            .SaveIfVersionAsync(
                Arg.Any<HashSet<string>>(),
                "Tenant",
                "t1",
                version,
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                AbortToken
            )
            .Returns("committed");
        _cache
            .TryInsertAllAsync(
                Arg.Any<IDictionary<string, SettingValueCacheItem>>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("cache down"));

        // when
        var result = await _sut.SetAllVersionedAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Theme"] = "Dark" },
            "Tenant",
            "t1",
            version,
            AbortToken
        );

        // then the save reports its commit and the stale entry goes
        result.Should().Be("committed");
        await _cache
            .Received(1)
            .RemoveAllAsync(
                Arg.Is<IEnumerable<string>>(keys =>
                    keys.SequenceEqual(new[] { SettingValueCacheItem.CalculateCacheKey("Theme", "Tenant", "t1") })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    [Theory]
    [InlineData("set")]
    [InlineData("set-all")]
    [InlineData("delete")]
    public async Task should_drop_the_entry_and_rethrow_when_the_cache_fails_after_an_unversioned_write(string call)
    {
        // given a write that lands and a cache that then rejects the refresh
        _repository
            .FindAllAsync("Theme", "Tenant", "t1", AbortToken)
            .Returns([new SettingValueRecord(Guid.NewGuid(), "Theme", "Dark", "Tenant", "t1")]);
        _cache
            .TryInsertAllAsync(
                Arg.Any<IDictionary<string, SettingValueCacheItem>>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("cache down"));

        // when
        Func<Task> act = call switch
        {
            "set" => () => _sut.SetAsync("Theme", "Dark", "Tenant", "t1", AbortToken),
            "set-all" => () =>
                _sut.SetAllAsync(
                    new Dictionary<string, string?>(StringComparer.Ordinal) { ["Theme"] = "Dark" },
                    "Tenant",
                    "t1",
                    AbortToken
                ),
            _ => () => _sut.DeleteAsync("Theme", "Tenant", "t1", AbortToken),
        };

        // then the caller sees the fault, and the stale entry goes so the next read loads the stored value
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("cache down");
        await _cache
            .Received(1)
            .RemoveAllAsync(
                Arg.Is<IEnumerable<string>>(keys =>
                    keys.SequenceEqual(new[] { SettingValueCacheItem.CalculateCacheKey("Theme", "Tenant", "t1") })
                ),
                Arg.Any<CancellationToken>()
            );
    }

    #region GetOrDefaultAsync

    [Fact]
    public async Task should_get_value_from_cache()
    {
        // given
        const string name = "TestSetting";
        const string providerName = "TestProvider";
        const string? providerKey = null;
        const string expectedValue = "cached-value";
        var cacheKey = SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey);

        _cache
            .GetAsync(cacheKey, AbortToken)
            .Returns(new CacheValue<SettingValueCacheItem>(new SettingValueCacheItem(expectedValue), hasValue: true));

        // when
        var result = await _sut.GetOrDefaultAsync(name, providerName, providerKey, AbortToken);

        // then
        result.Should().Be(expectedValue);
        await _repository
            .DidNotReceive()
            .GetListAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_get_value_from_repository()
    {
        // given
        const string name = "TestSetting";
        const string providerName = "TestProvider";
        const string? providerKey = null;
        const string expectedValue = "repo-value";
        var cacheKey = SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey);

        _cache.GetAsync(cacheKey, AbortToken).Returns(CacheValue<SettingValueCacheItem>.NoValue);

        List<SettingDefinition> definitions = [new(name)];
        _definitionManager.GetAllAsync(AbortToken).Returns(definitions);

        List<SettingValueRecord> records = [new(Guid.NewGuid(), name, expectedValue, providerName, providerKey)];
        _repository.GetListAsync(providerName, providerKey, AbortToken).Returns(records);

        // when
        var result = await _sut.GetOrDefaultAsync(name, providerName, providerKey, AbortToken);

        // then
        result.Should().Be(expectedValue);
    }

    [Fact]
    public async Task should_cache_value_after_retrieval()
    {
        // given
        const string name = "TestSetting";
        const string providerName = "TestProvider";
        const string? providerKey = null;
        const string expectedValue = "repo-value";
        var cacheKey = SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey);

        _cache.GetAsync(cacheKey, AbortToken).Returns(CacheValue<SettingValueCacheItem>.NoValue);

        List<SettingDefinition> definitions = [new(name)];
        _definitionManager.GetAllAsync(AbortToken).Returns(definitions);

        List<SettingValueRecord> records = [new(Guid.NewGuid(), name, expectedValue, providerName, providerKey)];
        _repository.GetListAsync(providerName, providerKey, AbortToken).Returns(records);

        // when
        await _sut.GetOrDefaultAsync(name, providerName, providerKey, AbortToken);

        // then
        await _cache
            .Received(1)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, SettingValueCacheItem>>(items =>
                    items.ContainsKey(cacheKey) && items[cacheKey].Value == expectedValue
                ),
                Arg.Any<TimeSpan?>(),
                AbortToken
            );
    }

    [Fact]
    public async Task should_load_once_when_concurrent_reads_miss_the_same_provider_key()
    {
        // given
        const string name = "TestSetting";
        var providerName = $"Provider-{Guid.NewGuid():N}";
        const string providerKey = "user-1";
        var cacheKey = SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey);
        CacheValue<SettingValueCacheItem> cached = CacheValue<SettingValueCacheItem>.NoValue;

        _cache.GetAsync(cacheKey, AbortToken).Returns(_ => cached);
        _cache
            .TryInsertAllAsync(Arg.Any<IDictionary<string, SettingValueCacheItem>>(), Arg.Any<TimeSpan?>(), AbortToken)
            .Returns(call =>
            {
                var items = call.ArgAt<IDictionary<string, SettingValueCacheItem>>(0);

                if (items.TryGetValue(cacheKey, out var item))
                {
                    cached = new CacheValue<SettingValueCacheItem>(item, hasValue: true);
                }

                return ValueTask.FromResult(items.Count);
            });

        _definitionManager.GetAllAsync(AbortToken).Returns([new SettingDefinition(name)]);

        var load = new TaskCompletionSource<List<SettingValueRecord>>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        _repository.GetListAsync(providerName, providerKey, AbortToken).Returns(_ => load.Task);

        // when
        var first = _sut.GetOrDefaultAsync(name, providerName, providerKey, AbortToken);
        var second = _sut.GetOrDefaultAsync(name, providerName, providerKey, AbortToken);
        load.SetResult([new(Guid.NewGuid(), name, "repo-value", providerName, providerKey)]);
        var results = await Task.WhenAll(first, second);

        // then
        results.Should().Equal("repo-value", "repo-value");
        await _repository.Received(1).GetListAsync(providerName, providerKey, AbortToken);
        await _cache
            .Received(1)
            .TryInsertAllAsync(
                Arg.Is<IDictionary<string, SettingValueCacheItem>>(items => items.ContainsKey(cacheKey)),
                Arg.Any<TimeSpan?>(),
                AbortToken
            );
    }

    #endregion

    #region SetAllAsync

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task should_store_a_blank_value(string blank)
    {
        // when
        await _sut.SetAllAsync(
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["Theme"] = blank },
            "Tenant",
            "t1",
            AbortToken
        );

        // then
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows =>
                    rows.Count == 1 && rows.Single().Value == blank
                ),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows => rows.Count == 0),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(rows => rows.Count == 0),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_apply_a_batch_as_one_repository_change_set_and_refresh_the_cache()
    {
        // given the scope stores A and B; the batch updates A, clears B, adds C, and clears D which was never stored
        const string providerName = "TestProvider";
        const string providerKey = "tenant-1";
        var existingA = new SettingValueRecord(Guid.NewGuid(), "A", "old-a", providerName, providerKey);
        var existingB = new SettingValueRecord(Guid.NewGuid(), "B", "old-b", providerName, providerKey);
        // the plan reads A and B; the read-back after the save sees A updated, B deleted, and C inserted
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), providerName, providerKey, Arg.Any<CancellationToken>())
            .Returns(
                [existingA, existingB],
                [
                    new SettingValueRecord(existingA.Id, "A", "new-a", providerName, providerKey),
                    new SettingValueRecord(Guid.NewGuid(), "C", "new-c", providerName, providerKey),
                ]
            );
        _guidGenerator.Create().Returns(Guid.NewGuid());
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["A"] = "new-a",
            ["B"] = null,
            ["C"] = "new-c",
            ["D"] = null,
        };

        // when
        await _sut.SetAllAsync(values, providerName, providerKey, AbortToken);

        // then it reads once to plan the batch, once to read the saved rows back for the cache
        await _repository
            .Received(2)
            .GetListAsync(
                Arg.Is<HashSet<string>>(names => names.SetEquals(new[] { "A", "B", "C", "D" })),
                providerName,
                providerKey,
                Arg.Any<CancellationToken>()
            );
        // the read-back feeds the cache after the commit, so it ignores the caller's token
        await _repository
            .Received(1)
            .GetListAsync(Arg.Any<HashSet<string>>(), providerName, providerKey, CancellationToken.None);
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(inserted =>
                    inserted.Count == 1 && inserted.Single().Name == "C" && inserted.Single().Value == "new-c"
                ),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(updated =>
                    updated.Count == 1 && updated.Single() == existingA && existingA.Value == "new-a"
                ),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(deleted =>
                    deleted.Count == 1 && deleted.Single() == existingB
                ),
                AbortToken
            );
        // a deleted (or never stored) name is written as empty rather than removed
        _InsertedValues()
            .Should()
            .Equal(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [SettingValueCacheItem.CalculateCacheKey("A", providerName, providerKey)] = "new-a",
                    [SettingValueCacheItem.CalculateCacheKey("B", providerName, providerKey)] = null,
                    [SettingValueCacheItem.CalculateCacheKey("C", providerName, providerKey)] = "new-c",
                    [SettingValueCacheItem.CalculateCacheKey("D", providerName, providerKey)] = null,
                }
            );
    }

    [Fact]
    public async Task should_leave_the_cache_untouched_when_the_repository_rejects_the_batch()
    {
        // given
        const string providerName = "TestProvider";
        _repository.GetListAsync(Arg.Any<HashSet<string>>(), providerName, null, AbortToken).Returns([]);
        _guidGenerator.Create().Returns(Guid.NewGuid());
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("write failed"));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "a", ["B"] = null };

        // when
        var act = async () => await _sut.SetAllAsync(values, providerName, null, AbortToken);

        // then a reader keeps seeing the values the store still holds
        await act.Should().ThrowAsync<InvalidOperationException>();
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_plan_again_and_update_when_a_concurrent_writer_inserted_the_row()
    {
        // given the first read finds nothing, but another writer inserts the row before this batch saves
        const string providerName = "TestProvider";
        const string providerKey = "tenant-1";
        var concurrent = new SettingValueRecord(Guid.NewGuid(), "A", "theirs", providerName, providerKey);
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), providerName, providerKey, Arg.Any<CancellationToken>())
            .Returns([], [concurrent], [concurrent]);
        _guidGenerator.Create().Returns(Guid.NewGuid());
        var saves = new List<(int Inserted, int Updated)>();
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                AbortToken
            )
            .Returns(call =>
            {
                saves.Add(
                    (
                        call.ArgAt<IReadOnlyCollection<SettingValueRecord>>(0).Count,
                        call.ArgAt<IReadOnlyCollection<SettingValueRecord>>(1).Count
                    )
                );

                return saves.Count == 1
                    ? Task.FromException(new InvalidOperationException("duplicate key"))
                    : Task.CompletedTask;
            });
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "ours" };

        // when
        await _sut.SetAllAsync(values, providerName, providerKey, AbortToken);

        // then the retry updates the row the other writer created, and the last writer's value wins
        saves.Should().Equal((1, 0), (0, 1));
        concurrent.Value.Should().Be("ours");
    }

    [Fact]
    public async Task should_retry_set_async_on_concurrent_first_insert_unique_violation()
    {
        // given two first-time SetAsync writers race on an absent key and the competitor inserts first
        const string providerName = "TestProvider";
        const string providerKey = "tenant-1";
        var concurrent = new SettingValueRecord(Guid.NewGuid(), "A", "theirs", providerName, providerKey);
        _repository.FindAsync("A", providerName, providerKey, AbortToken).Returns((SettingValueRecord?)null);
        _repository.InsertAsync(Arg.Any<SettingValueRecord>(), AbortToken).ThrowsAsync(new FakeDbException("23505"));
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), providerName, providerKey, Arg.Any<CancellationToken>())
            .Returns([], [concurrent], [concurrent]);
        _guidGenerator.Create().Returns(Guid.NewGuid());
        var saves = new List<(int Inserted, int Updated)>();
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                AbortToken
            )
            .Returns(call =>
            {
                saves.Add(
                    (
                        call.ArgAt<IReadOnlyCollection<SettingValueRecord>>(0).Count,
                        call.ArgAt<IReadOnlyCollection<SettingValueRecord>>(1).Count
                    )
                );

                return saves.Count == 1 ? Task.FromException(new FakeDbException("23505")) : Task.CompletedTask;
            });

        // when
        await _sut.SetAsync("A", "ours", providerName, providerKey, AbortToken);

        // then SetAsync retries through SaveAsync and updates the competitor's row
        saves.Should().Equal((1, 0), (0, 1));
        concurrent.Value.Should().Be("ours");
    }

    [Fact]
    public async Task should_plan_again_after_a_deadlock_whose_winner_has_not_committed_yet()
    {
        // given the first save is the deadlock victim, and every read still shows the rows it planned over
        const string providerName = "TestProvider";
        _repository.GetListAsync(Arg.Any<HashSet<string>>(), providerName, null, AbortToken).Returns([]);
        _guidGenerator.Create().Returns(Guid.NewGuid());
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(Task.FromException(new FakeDbException("40P01")), Task.CompletedTask);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "a" };

        // when
        await _sut.SetAllAsync(values, providerName, null, AbortToken);

        // then
        await _repository.ReceivedWithAnyArgs(2).SaveAsync(default!, default!, default!, AbortToken);
    }

    [Fact]
    public async Task should_surface_the_save_failure_when_the_check_for_another_writer_fails_too()
    {
        // given
        const string providerName = "TestProvider";
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), providerName, null, AbortToken)
            .Returns(
                Task.FromResult(new List<SettingValueRecord>()),
                Task.FromException<List<SettingValueRecord>>(new TimeoutException("read failed"))
            );
        _guidGenerator.Create().Returns(Guid.NewGuid());
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("value too long"));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "a" };

        // when
        var act = () => _sut.SetAllAsync(values, providerName, null, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("value too long");
    }

    [Fact]
    public async Task should_surface_the_cancellation_when_the_caller_cancels_the_check_for_another_writer()
    {
        // given
        const string providerName = "TestProvider";
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), providerName, null, cancellation.Token)
            .Returns(
                static _ => Task.FromResult(new List<SettingValueRecord>()),
                _ =>
                {
                    cancellation.Cancel();

                    return Task.FromCanceled<List<SettingValueRecord>>(cancellation.Token);
                }
            );
        _guidGenerator.Create().Returns(Guid.NewGuid());
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("duplicate key"));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "a" };

        // when
        var act = () => _sut.SetAllAsync(values, providerName, null, cancellation.Token);

        // then
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("23505")]
    public async Task should_rethrow_a_save_failure_when_no_other_writer_changed_the_rows(string? sqlState)
    {
        // given a failure that names no competing writer, which a unique violation on another row does not either
        Exception failure = sqlState is null
            ? new InvalidOperationException("value too long")
            : new FakeDbException(sqlState);
        const string providerName = "TestProvider";
        _repository.GetListAsync(Arg.Any<HashSet<string>>(), providerName, null, AbortToken).Returns([]);
        _guidGenerator.Create().Returns(Guid.NewGuid());
        _repository
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(failure);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "a" };

        // when
        var act = async () => await _sut.SetAllAsync(values, providerName, null, AbortToken);

        // then
        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(failure);
        await _repository
            .Received(1)
            .SaveAsync(
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<CancellationToken>()
            );
    }

    #endregion

    #region DeleteAsync

    [Fact]
    public async Task should_drop_another_scope_entry_whose_refresh_fails_and_still_refresh_the_requested_scope()
    {
        // given a delete without a key that removes rows from its own scope and another one, and a cache that rejects
        // only the other scope's refresh
        const string name = "Theme";
        var otherKey = SettingValueCacheItem.CalculateCacheKey(name, "Tenant", "t1");
        var requestedKey = SettingValueCacheItem.CalculateCacheKey(name, "Tenant", null);
        List<SettingValueRecord> records =
        [
            new(Guid.NewGuid(), name, "value", "Tenant", "t1"),
            new(Guid.NewGuid(), name, "value", "Tenant", null),
        ];
        _repository.FindAllAsync(name, "Tenant", null, AbortToken).Returns(records);
        _cache
            .GetAllAsync(Arg.Is<IEnumerable<string>>(keys => keys.Contains(otherKey)), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache down"));

        // when
        var act = () => _sut.DeleteAsync(name, "Tenant", null, AbortToken);

        // then
        await act.Should().NotThrowAsync();
        await _cache
            .Received(1)
            .RemoveAllAsync(
                Arg.Is<IEnumerable<string>>(keys => keys.SequenceEqual(new[] { otherKey })),
                Arg.Any<CancellationToken>()
            );
        _InsertedValues()
            .Should()
            .Equal(new Dictionary<string, string?>(StringComparer.Ordinal) { [requestedKey] = null });
    }

    [Fact]
    public async Task should_delete_value()
    {
        // given
        const string name = "TestSetting";
        const string providerName = "TestProvider";
        const string? providerKey = null;
        var recordId = Guid.NewGuid();
        List<SettingValueRecord> records = [new(recordId, name, "value", providerName, providerKey)];

        _repository.FindAllAsync(name, providerName, providerKey, AbortToken).Returns(records);

        // when
        await _sut.DeleteAsync(name, providerName, providerKey, AbortToken);

        // then
        await _repository.Received(1).DeleteAsync(records, AbortToken);
    }

    [Fact]
    public async Task should_invalidate_cache_on_delete()
    {
        // given
        const string name = "TestSetting";
        const string providerName = "TestProvider";
        const string? providerKey = null;
        var cacheKey = SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey);
        List<SettingValueRecord> records = [new(Guid.NewGuid(), name, "value", providerName, providerKey)];

        _repository.FindAllAsync(name, providerName, providerKey, AbortToken).Returns(records);

        // when
        await _sut.DeleteAsync(name, providerName, providerKey, AbortToken);

        // then the entry is written as empty rather than removed
        _InsertedValues()
            .Should()
            .Equal(new Dictionary<string, string?>(StringComparer.Ordinal) { [cacheKey] = null });
    }

    [Fact]
    public async Task should_cache_the_absence_without_deleting_when_no_records_found()
    {
        // given
        const string name = "TestSetting";
        const string providerName = "TestProvider";
        const string? providerKey = null;

        _repository.FindAllAsync(name, providerName, providerKey, AbortToken).Returns([]);

        // when
        await _sut.DeleteAsync(name, providerName, providerKey, AbortToken);

        // then
        await _repository
            .DidNotReceive()
            .DeleteAsync(Arg.Any<IReadOnlyCollection<SettingValueRecord>>(), Arg.Any<CancellationToken>());
        _InsertedValues()
            .Should()
            .Equal(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey)] = null,
                }
            );
        await _cache.DidNotReceiveWithAnyArgs().RemoveAllAsync(default!, AbortToken);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("scope")]
    public async Task should_clear_what_a_failed_delete_left_cached_when_the_retry_finds_no_row(string call)
    {
        // given an earlier delete that removed the row but could neither update nor remove its cache entry
        var staleKey = SettingValueCacheItem.CalculateCacheKey("Theme", "Tenant", "t1");
        var emptyKey = SettingValueCacheItem.CalculateCacheKey("Layout", "Tenant", "t1");
        var stale = new SettingValueCacheItem("Dark");
        _definitionManager
            .GetAllAsync(AbortToken)
            .Returns([new SettingDefinition("Theme"), new SettingDefinition("Layout")]);
        _repository.FindAllAsync("Theme", "Tenant", "t1", AbortToken).Returns([]);
        _repository.GetListAsync("Tenant", "t1", AbortToken).Returns([]);
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(
                new Dictionary<string, CacheValue<SettingValueCacheItem>>(StringComparer.Ordinal)
                {
                    [staleKey] = new(stale, hasValue: true),
                    [emptyKey] = new(new SettingValueCacheItem(null), hasValue: true),
                }
            );
        _cache
            .TryReplaceIfEqualAsync(
                Arg.Any<string>(),
                Arg.Any<SettingValueCacheItem?>(),
                Arg.Any<SettingValueCacheItem?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(true);

        // when
        IReadOnlyList<string> removed = ["Theme"];

        if (string.Equals(call, "name", StringComparison.Ordinal))
        {
            await _sut.DeleteAsync("Theme", "Tenant", "t1", AbortToken);
        }
        else
        {
            removed = await _sut.DeleteAsync("Tenant", "t1", AbortToken);
        }

        // then only the entry that still held a value is emptied, and its name is returned to be announced
        removed.Should().Equal("Theme");
        await _cache
            .Received(1)
            .TryReplaceIfEqualAsync(
                staleKey,
                stale,
                Arg.Is<SettingValueCacheItem?>(static item => item!.Value == null),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            );
        await _cache
            .DidNotReceive()
            .TryReplaceIfEqualAsync(
                emptyKey,
                Arg.Any<SettingValueCacheItem?>(),
                Arg.Any<SettingValueCacheItem?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_delete_all_records_in_a_scope_in_one_batch_and_sync_cache()
    {
        // given
        const string providerName = "Tenant";
        const string providerKey = "tenant-123";
        List<SettingValueRecord> records =
        [
            new(Guid.NewGuid(), "Setting1", "v1", providerName, providerKey),
            new(Guid.NewGuid(), "Setting2", "v2", providerName, providerKey),
            new(Guid.NewGuid(), "Setting3", "v3", providerName, providerKey),
        ];

        _repository.GetListAsync(providerName, providerKey, AbortToken).Returns(records);
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), providerName, providerKey, Arg.Any<CancellationToken>())
            .Returns([]);

        // when
        var removed = await _sut.DeleteAsync(providerName, providerKey, AbortToken);

        // then
        removed.Should().BeEquivalentTo(["Setting1", "Setting2", "Setting3"]);
        await _repository.Received(1).GetListAsync(providerName, providerKey, AbortToken);
        await _repository.Received(1).DeleteAsync(records, AbortToken);
        await _repository
            .DidNotReceive()
            .FindAllAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_return_empty_and_skip_delete_when_scope_has_no_records()
    {
        // given
        _repository.GetListAsync("Tenant", "empty-tenant", AbortToken).Returns([]);

        // when
        var removed = await _sut.DeleteAsync("Tenant", "empty-tenant", AbortToken);

        // then
        removed.Should().BeEmpty();
        await _repository
            .DidNotReceive()
            .DeleteAsync(Arg.Any<IReadOnlyCollection<SettingValueRecord>>(), Arg.Any<CancellationToken>());
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    #endregion

    #region GetAllProviderValuesAsync

    [Fact]
    public async Task should_get_all_provider_values()
    {
        // given
        const string providerName = "TestProvider";
        const string? providerKey = "tenant-123";
        List<SettingValueRecord> records =
        [
            new(Guid.NewGuid(), "Setting1", "value1", providerName, providerKey),
            new(Guid.NewGuid(), "Setting2", "value2", providerName, providerKey),
        ];

        _repository.GetListAsync(providerName, providerKey, AbortToken).Returns(records);

        // when
        var result = await _sut.GetAllProviderValuesAsync(providerName, providerKey, AbortToken);

        // then
        result.Should().HaveCount(2);
        result.Should().Contain(sv => sv.Name == "Setting1" && sv.Value == "value1");
        result.Should().Contain(sv => sv.Name == "Setting2" && sv.Value == "value2");
    }

    #endregion

    #region Surrounding white space

    // SQL Server ignores trailing spaces when comparing keys and PostgreSQL does not, so a padded key part would
    // address another key's row on one provider only; the store must refuse it before any storage call.
    public static readonly TheoryData<string> PaddedKeyCalls =
    [
        "get-name",
        "get-provider-name",
        "get-provider-key",
        "get-leading-provider-key",
        "get-all-provider-values",
        "get-all-names",
        "get-all-provider-key",
        "set-name",
        "set-provider-key",
        "set-all-names",
        "set-all-provider-key",
        "delete-provider-key",
        "delete-scope-provider-key",
    ];

    [Theory]
    [MemberData(nameof(PaddedKeyCalls))]
    public async Task should_refuse_key_with_surrounding_white_space_before_touching_storage(string call)
    {
        // when
        Func<Task> action = call switch
        {
            "get-name" => async () => await _sut.GetOrDefaultAsync("Theme ", "Tenant", "acme", AbortToken),
            "get-provider-name" => async () => await _sut.GetOrDefaultAsync("Theme", "Tenant ", "acme", AbortToken),
            "get-provider-key" => async () => await _sut.GetOrDefaultAsync("Theme", "Tenant", "acme ", AbortToken),
            "get-leading-provider-key" => async () =>
                await _sut.GetOrDefaultAsync("Theme", "Tenant", " acme", AbortToken),
            "get-all-provider-values" => async () =>
                await _sut.GetAllProviderValuesAsync("Tenant", "acme ", AbortToken),
            "get-all-names" => async () => await _sut.GetAllAsync(["Theme", "Font "], "Tenant", "acme", AbortToken),
            "get-all-provider-key" => async () =>
                await _sut.GetAllAsync(["Theme", "Font"], "Tenant", "acme ", AbortToken),
            "set-name" => async () => await _sut.SetAsync("Theme ", "Dark", "Tenant", "acme", AbortToken),
            "set-provider-key" => async () => await _sut.SetAsync("Theme", "Dark", "Tenant", "acme ", AbortToken),
            "set-all-names" => async () =>
                await _sut.SetAllAsync(
                    new Dictionary<string, string?>(StringComparer.Ordinal) { ["Theme "] = "Dark" },
                    "Tenant",
                    "acme",
                    AbortToken
                ),
            "set-all-provider-key" => async () =>
                await _sut.SetAllAsync(
                    new Dictionary<string, string?>(StringComparer.Ordinal) { ["Theme"] = "Dark" },
                    "Tenant",
                    "acme ",
                    AbortToken
                ),
            "delete-provider-key" => async () => await _sut.DeleteAsync("Theme", "Tenant", "acme ", AbortToken),
            "delete-scope-provider-key" => async () => await _sut.DeleteAsync("Tenant", "acme ", AbortToken),
            _ => throw new ArgumentOutOfRangeException(nameof(call), call, null),
        };

        // then
        await action.Should().ThrowExactlyAsync<ArgumentException>().WithMessage("*starts or ends with white space*");
        _repository.ReceivedCalls().Should().BeEmpty();
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_key_with_a_nul_or_an_unpaired_surrogate_before_touching_storage()
    {
        // PostgreSQL fails the statement on NUL, and SqlClient sends an unpaired surrogate as U+FFFD, so SQL Server
        // would address one row for keys that differ only in which lone surrogate they carry.
        Func<Task>[] calls =
        [
            async () => await _sut.GetOrDefaultAsync("Theme", "Tenant", "ac\0me", AbortToken),
            async () => await _sut.GetOrDefaultAsync("Theme" + (char)0xDC00, "Tenant", "acme", AbortToken),
        ];

        foreach (var call in calls)
        {
            await call.Should()
                .ThrowExactlyAsync<ArgumentException>()
                .WithMessage("*storage providers would disagree*");
        }

        _repository.ReceivedCalls().Should().BeEmpty();
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    #endregion

    /// <summary>The value each cache key was inserted with, read from the calls the cache received.</summary>
    private Dictionary<string, string?> _InsertedValues()
    {
        return _cache
            .ReceivedCalls()
            .Where(call =>
                string.Equals(call.GetMethodInfo().Name, nameof(ICache<>.TryInsertAllAsync), StringComparison.Ordinal)
            )
            .SelectMany(call => (IDictionary<string, SettingValueCacheItem>)call.GetArguments()[0]!)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal);
    }

    private sealed class FakeDbException(string sqlState) : DbException("fake database failure")
    {
        public override string SqlState => sqlState;
    }
}
