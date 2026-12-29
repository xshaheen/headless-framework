// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless;
using Headless.Caching;
using Headless.Settings;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute.ExceptionExtensions;

namespace Tests.Values;

public sealed class SettingValueStoreUnitOfWorkTests : TestBase
{
    private const string _Provider = "Tenant";
    private const string _Key = "tenant-a";

    private readonly ISettingDefinitionManager _definitionManager = Substitute.For<ISettingDefinitionManager>();
    private readonly ISettingValueRecordRepository _repository = Substitute.For<ISettingValueRecordRepository>();
    private readonly ICache<SettingValueCacheItem> _cache = Substitute.For<ICache<SettingValueCacheItem>>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();
    private readonly List<Func<ValueTask>> _afterCommit = [];
    private readonly SettingValueStore _sut;

    public SettingValueStoreUnitOfWorkTests()
    {
        var guidGenerator = Substitute.For<IGuidGenerator>();
        guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _unit.OnCompleted(Arg.Do<Func<ValueTask>>(_afterCommit.Add)).Returns(Substitute.For<IDisposable>());
        _definitionManager.GetAllAsync(Arg.Any<CancellationToken>()).Returns([]);

        // After the commit the store reads the written names back and inserts them into an empty cache.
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

        _sut = new SettingValueStore(
            _repository,
            _definitionManager,
            guidGenerator,
            _cache,
            Options.Create(new SettingManagementOptions()),
            NullLogger<SettingValueStore>.Instance
        );
    }

    [Fact]
    public async Task should_plan_the_batch_inside_the_unit_and_clear_every_key_only_after_commit()
    {
        // given A has a row, B has none, and C is cleared without a row
        var existing = new SettingValueRecord(Guid.NewGuid(), "A", "1", _Provider, _Key);
        _repository
            .GetListEnlistedAsync(_unit, Arg.Any<HashSet<string>>(), _Provider, _Key, AbortToken)
            .Returns([existing]);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["A"] = "2",
            ["B"] = "1",
            ["C"] = null,
        };

        // when
        await _sut.SetAllEnlistedAsync(_unit, values, _Provider, _Key, AbortToken);

        // then
        await _repository
            .Received(1)
            .SaveEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(x => x.Single().Name == "B"),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(x => x.Single().Value == "2"),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(x => x.Count == 0),
                AbortToken
            );
        _cache.ReceivedCalls().Should().BeEmpty();

        // the committed rows, read back after the commit
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), _Provider, _Key, Arg.Any<CancellationToken>())
            .Returns([
                new SettingValueRecord(existing.Id, "A", "2", _Provider, _Key),
                new SettingValueRecord(Guid.NewGuid(), "B", "1", _Provider, _Key),
            ]);

        await _CommitAsync();
        _InsertedValues()
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [_CacheKey("A")] = "2",
                    [_CacheKey("B")] = "1",
                    [_CacheKey("C")] = null,
                }
            );
    }

    [Fact]
    public async Task should_try_an_enlisted_batch_once_and_leave_the_retry_to_the_unit()
    {
        // given
        _repository.GetListEnlistedAsync(_unit, Arg.Any<HashSet<string>>(), _Provider, _Key, AbortToken).Returns([]);
        _repository
            .SaveEnlistedAsync(
                _unit,
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                AbortToken
            )
            .ThrowsAsync(new InvalidOperationException("duplicate key"));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "1" };

        // when
        var act = () => _sut.SetAllEnlistedAsync(_unit, values, _Provider, _Key, AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("duplicate key");
        await _repository
            .Received(1)
            .GetListEnlistedAsync(_unit, Arg.Any<HashSet<string>>(), _Provider, _Key, AbortToken);
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_a_versioned_save_planned_from_rows_that_changed_and_changed_back()
    {
        // given a version read while A was "1", and another writer whose "2" is all the save's own read sees
        var id = Guid.NewGuid();
        HashSet<string> names = ["A"];
        var version = SettingValueVersion.Compute(
            _Provider,
            _Key,
            names,
            [new SettingValueRecord(id, "A", "1", _Provider, _Key)]
        );
        _repository
            .GetListEnlistedAsync(_unit, Arg.Any<HashSet<string>>(), _Provider, _Key, AbortToken)
            .Returns([new SettingValueRecord(id, "A", "2", _Provider, _Key)]);

        // the writer restores "1" before the repository holds the group, so the check it makes there passes
        _repository
            .SaveIfVersionEnlistedAsync(
                _unit,
                Arg.Any<HashSet<string>>(),
                _Provider,
                _Key,
                version,
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                Arg.Any<IReadOnlyCollection<SettingValueRecord>>(),
                AbortToken
            )
            .Returns(version);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "2" };

        // when
        var act = () => _sut.SetAllVersionedEnlistedAsync(_unit, values, _Provider, _Key, version, AbortToken);

        // then the save fails instead of reporting a "2" it never wrote
        await act.Should().ThrowExactlyAsync<DBConcurrencyException>();
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_read_inside_the_unit_without_the_cache()
    {
        // given
        _repository
            .GetListEnlistedAsync(_unit, Arg.Any<HashSet<string>>(), _Provider, _Key, AbortToken)
            .Returns([new SettingValueRecord(Guid.NewGuid(), "A", "written-in-unit", _Provider, _Key)]);

        // when
        var value = await _sut.GetOrDefaultEnlistedAsync(_unit, "A", _Provider, _Key, AbortToken);

        // then
        value.Should().Be("written-in-unit");
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_null_when_the_unit_sees_no_stored_value()
    {
        // given
        _repository.GetListEnlistedAsync(_unit, Arg.Any<HashSet<string>>(), _Provider, _Key, AbortToken).Returns([]);

        // when
        var value = await _sut.GetOrDefaultEnlistedAsync(_unit, "A", _Provider, _Key, AbortToken);

        // then
        value.Should().BeNull();
    }

    [Fact]
    public async Task should_delete_a_scope_inside_the_unit_and_return_the_removed_names()
    {
        // given
        List<SettingValueRecord> records =
        [
            new(Guid.NewGuid(), "A", "1", _Provider, _Key),
            new(Guid.NewGuid(), "B", "2", _Provider, _Key),
        ];
        _repository.GetListEnlistedAsync(_unit, _Provider, _Key, AbortToken).Returns(records);

        // when
        var removed = await _sut.DeleteEnlistedAsync(_unit, _Provider, _Key, AbortToken);

        // then
        removed.Should().BeEquivalentTo("A", "B");
        await _repository
            .Received(1)
            .SaveEnlistedAsync(
                _unit,
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(x => x.Count == 0),
                Arg.Is<IReadOnlyCollection<SettingValueRecord>>(x => x.Count == 0),
                records,
                AbortToken
            );
        _cache.ReceivedCalls().Should().BeEmpty();
        _repository.GetListAsync(Arg.Any<HashSet<string>>(), _Provider, _Key, Arg.Any<CancellationToken>()).Returns([]);

        await _CommitAsync();
        _InsertedValues()
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [_CacheKey("A")] = null,
                    [_CacheKey("B")] = null,
                }
            );
    }

    [Fact]
    public async Task should_settle_cache_after_commit_without_deleting_when_an_enlisted_delete_finds_no_values()
    {
        // given
        _definitionManager.GetAllAsync(Arg.Any<CancellationToken>()).Returns([new SettingDefinition("A")]);
        _repository.GetListEnlistedAsync(_unit, _Provider, _Key, AbortToken).Returns([]);

        // when the delete finds no rows and the unit is never completed
        var removed = await _sut.DeleteEnlistedAsync(_unit, _Provider, _Key, AbortToken);

        // then nothing is deleted in storage, one post-commit callback is registered, and the cache stays untouched
        removed.Should().BeEmpty();
        _afterCommit.Should().ContainSingle();
        await _repository
            .DidNotReceiveWithAnyArgs()
            .SaveEnlistedAsync(default!, default!, default!, default!, AbortToken);
        _cache.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_repair_stale_cache_when_enlisted_delete_is_retried_after_cache_outage()
    {
        // given defined settings A (with a DB row) and B (stale in cache), and a cache outage on the first unit
        var rows = new Dictionary<string, SettingValueRecord>(StringComparer.Ordinal)
        {
            ["A"] = new(Guid.NewGuid(), "A", "1", _Provider, _Key),
        };
        _definitionManager
            .GetAllAsync(Arg.Any<CancellationToken>())
            .Returns([new SettingDefinition("A"), new SettingDefinition("B")]);
        _repository
            .GetListEnlistedAsync(_unit, _Provider, _Key, Arg.Any<CancellationToken>())
            .Returns(_ => [.. rows.Values]);
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), _Provider, _Key, Arg.Any<CancellationToken>())
            .Returns(call => [.. rows.Values.Where(x => call.ArgAt<HashSet<string>>(0).Contains(x.Name))]);
        _repository
            .WhenForAnyArgs(x => x.SaveEnlistedAsync(default!, default!, default!, default!, AbortToken))
            .Do(call =>
            {
                foreach (var deleted in call.ArgAt<IReadOnlyCollection<SettingValueRecord>>(3))
                {
                    rows.Remove(deleted.Name);
                }
            });

        var entries = new Dictionary<string, SettingValueCacheItem>(StringComparer.Ordinal)
        {
            [_CacheKey("A")] = new("1"),
            [_CacheKey("B")] = new("stale"),
        };
        var outage = true;
        _WireRetryableCache(entries, () => outage);

        // when the first unit deletes while the cache is down and commits
        var firstRemoved = await _sut.DeleteEnlistedAsync(_unit, _Provider, _Key, AbortToken);
        firstRemoved.Should().Equal("A");
        _cache.ReceivedCalls().Should().BeEmpty();
        await _CommitAsync();

        rows.Should().BeEmpty();
        firstRemoved.Should().Equal("A");
        entries[_CacheKey("A")].Value.Should().Be("1");
        entries[_CacheKey("B")].Value.Should().Be("stale");

        // and after recovery a second unit repeats the delete and finds no rows
        outage = false;
        _afterCommit.Clear();
        var secondRemoved = await _sut.DeleteEnlistedAsync(_unit, _Provider, _Key, AbortToken);
        secondRemoved.Should().BeEmpty();
        await _CommitAsync();

        // then both values read as absent and the returned list was not mutated after commit
        secondRemoved.Should().BeEmpty();
        (await _sut.GetOrDefaultAsync("A", _Provider, _Key, AbortToken)).Should().BeNull();
        (await _sut.GetOrDefaultAsync("B", _Provider, _Key, AbortToken)).Should().BeNull();
    }

    [Fact]
    public async Task should_log_check_warning_and_not_throw_when_post_commit_delete_check_fails()
    {
        // given an empty enlisted delete whose post-commit definition lookup fails
        _repository.GetListEnlistedAsync(_unit, _Provider, _Key, AbortToken).Returns([]);
        _definitionManager
            .GetAllAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("catalog down"));
        var logs = new RecordingLoggerProvider();
        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
            builder.AddProvider(logs)
        );
        var sut = new SettingValueStore(
            _repository,
            _definitionManager,
            Substitute.For<IGuidGenerator>(),
            _cache,
            Options.Create(new SettingManagementOptions()),
            loggerFactory.CreateLogger<SettingValueStore>()
        );
        await sut.DeleteEnlistedAsync(_unit, _Provider, _Key, AbortToken);

        // when the unit commits
        var act = _CommitAsync;

        // then it does not throw and logs the cache-check warning event
        await act.Should().NotThrowAsync();
        logs.Entries.Should()
            .Contain(entry =>
                entry.Level == LogLevel.Warning
                && entry.EventId.Id == 3
                && entry.EventId.Name == "FailedToCheckSettingCacheAfterDelete"
            );
    }

    [Fact]
    public async Task should_log_rather_than_throw_when_the_cache_fails_after_commit()
    {
        // given
        _repository.GetListEnlistedAsync(_unit, Arg.Any<HashSet<string>>(), _Provider, _Key, AbortToken).Returns([]);
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache down"));
        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "1" };
        await _sut.SetAllEnlistedAsync(_unit, values, _Provider, _Key, AbortToken);

        // when
        var act = _CommitAsync;

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_refuse_a_padded_key_before_enlisting()
    {
        // when
        var act = () =>
            _sut.SetAllEnlistedAsync(
                _unit,
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["A"] = "1" },
                _Provider,
                "tenant-a ",
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<ArgumentException>();
        _repository.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_completed_unit_when_enlisted_set_all_receives_empty_values()
    {
        // given
        _unit.State.Returns(UnitOfWorkState.Completed);

        // when
        var act = () =>
            _sut.SetAllEnlistedAsync(
                _unit,
                new Dictionary<string, string?>(StringComparer.Ordinal),
                _Provider,
                _Key,
                AbortToken
            );

        // then
        await act.Should().ThrowExactlyAsync<InvalidOperationException>();
        _repository.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
    }

    [Fact]
    public async Task should_skip_repository_and_callbacks_when_enlisted_set_all_receives_empty_values_on_active_unit()
    {
        // given
        _unit.State.Returns(UnitOfWorkState.Active);

        // when
        await _sut.SetAllEnlistedAsync(
            _unit,
            new Dictionary<string, string?>(StringComparer.Ordinal),
            _Provider,
            _Key,
            AbortToken
        );

        // then
        _repository.ReceivedCalls().Should().BeEmpty();
        _cache.ReceivedCalls().Should().BeEmpty();
        _afterCommit.Should().BeEmpty();
    }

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

    private static string _CacheKey(string name)
    {
        return SettingValueCacheItem.CalculateCacheKey(name, _Provider, _Key);
    }

    private void _WireRetryableCache(Dictionary<string, SettingValueCacheItem> entries, Func<bool> isOutage)
    {
        _cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (isOutage())
                {
                    throw new IOException("cache unavailable");
                }

                var result = new Dictionary<string, CacheValue<SettingValueCacheItem>>(StringComparer.Ordinal);
                foreach (var key in call.Arg<IEnumerable<string>>())
                {
                    result[key] = entries.TryGetValue(key, out var item)
                        ? new CacheValue<SettingValueCacheItem>(item, hasValue: true)
                        : CacheValue<SettingValueCacheItem>.NoValue;
                }

                return ValueTask.FromResult<IDictionary<string, CacheValue<SettingValueCacheItem>>>(result);
            });
        _cache
            .GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.ArgAt<string>(0);
                return ValueTask.FromResult(
                    entries.TryGetValue(key, out var item)
                        ? new CacheValue<SettingValueCacheItem>(item, hasValue: true)
                        : CacheValue<SettingValueCacheItem>.NoValue
                );
            });
        _cache
            .TryInsertAllAsync(
                Arg.Any<IDictionary<string, SettingValueCacheItem>>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                if (isOutage())
                {
                    throw new IOException("cache unavailable");
                }

                var inserted = 0;
                foreach (var (key, item) in call.Arg<IDictionary<string, SettingValueCacheItem>>())
                {
                    if (entries.TryAdd(key, item))
                    {
                        inserted++;
                    }
                }

                return ValueTask.FromResult(inserted);
            });
        _cache
            .TryReplaceIfEqualAsync(
                Arg.Any<string>(),
                Arg.Any<SettingValueCacheItem>(),
                Arg.Any<SettingValueCacheItem>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                if (isOutage())
                {
                    throw new IOException("cache unavailable");
                }

                var key = call.ArgAt<string>(0);
                var expected = call.ArgAt<SettingValueCacheItem>(1);
                var replacement = call.ArgAt<SettingValueCacheItem>(2);
                if (!entries.TryGetValue(key, out var current) || !Equals(current, expected))
                {
                    return ValueTask.FromResult(false);
                }

                entries[key] = replacement;
                return ValueTask.FromResult(true);
            });
        _cache
            .RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (isOutage())
                {
                    throw new IOException("cache unavailable");
                }

                var removed = 0;
                foreach (var key in call.Arg<IEnumerable<string>>())
                {
                    if (entries.Remove(key))
                    {
                        removed++;
                    }
                }

                return ValueTask.FromResult(removed);
            });
    }

    private async Task _CommitAsync()
    {
        foreach (var work in _afterCommit)
        {
            await work();
        }
    }
}
