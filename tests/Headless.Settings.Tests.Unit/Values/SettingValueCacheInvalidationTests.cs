// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Settings;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Tests.Values;

/// <summary>
/// After a commit the store brings each written entry to what the repository holds. When that fails, the entry still
/// holds the value the write replaced, so it must go: the next read then loads the committed value instead of serving
/// the old one until the entry expires.
/// </summary>
public sealed class SettingValueCacheInvalidationTests : TestBase
{
    private const string _Provider = "Tenant";
    private const string _Key = "tenant-a";

    private static readonly string[] _Names = ["A", "B"];

    private readonly InMemoryCache _rootCache = new(new FakeTimeProvider(), new InMemoryCacheOptions());
    private readonly ISettingValueRecordRepository _repository = Substitute.For<ISettingValueRecordRepository>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();
    private readonly RecordingLoggerProvider _logs = new();
    private readonly List<Func<ValueTask>> _afterCommit = [];

    public SettingValueCacheInvalidationTests()
    {
        _unit.OnCompleted(Arg.Do<Func<ValueTask>>(_afterCommit.Add)).Returns(Substitute.For<IDisposable>());
    }

    [Fact]
    public async Task should_remove_every_synced_entry_when_the_sync_after_commit_cannot_read_the_store()
    {
        // given entries holding the values the write replaced, and a store read that fails after the commit
        var cache = new Cache<SettingValueCacheItem>(_rootCache);

        foreach (var name in _Names)
        {
            await cache.UpsertAsync(_CacheKey(name), new SettingValueCacheItem("old"), null, AbortToken);
        }

        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), _Provider, _Key, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("store down"));

        // when
        _SyncAfterCommit(cache);
        await _CommitAsync();

        // then the next read misses and loads the committed value from the store
        foreach (var name in _Names)
        {
            (await cache.GetAsync(_CacheKey(name), AbortToken)).HasValue.Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_log_both_failures_and_not_throw_when_the_cache_rejects_the_sync_and_the_removal()
    {
        // given a cache that fails every write
        var cache = Substitute.For<ICache<SettingValueCacheItem>>();
        cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, CacheValue<SettingValueCacheItem>>(StringComparer.Ordinal));
        cache
            .TryInsertAsync(
                Arg.Any<string>(),
                Arg.Any<SettingValueCacheItem?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("cache down"));
        cache
            .RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache still down"));
        _repository.GetListAsync(Arg.Any<HashSet<string>>(), _Provider, _Key, Arg.Any<CancellationToken>()).Returns([]);
        _SyncAfterCommit(cache);

        // when
        var act = _CommitAsync;

        // then
        await act.Should().NotThrowAsync();
        await cache
            .Received(1)
            .RemoveAllAsync(
                Arg.Is<IEnumerable<string>>(keys => keys.Order().SequenceEqual(_Names.Select(_CacheKey).Order())),
                Arg.Any<CancellationToken>()
            );
        _logs
            .Entries.Select(entry => (entry.Level, entry.EventId.Name, entry.Exception?.Message))
            .Should()
            .Equal(
                (LogLevel.Warning, "FailedToInvalidateSettingCacheAfterCommit", "cache down"),
                (LogLevel.Error, "FailedToRemoveSettingCacheAfterFailedSync", "cache still down")
            );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _rootCache.Dispose();
        await base.DisposeAsyncCore();
    }

    private void _SyncAfterCommit(ICache<SettingValueCacheItem> cache)
    {
        SettingValueCacheInvalidation.SyncAfterCommit(
            _unit,
            cache,
            _repository,
            _Names,
            _Provider,
            _Key,
            TimeSpan.FromMinutes(5),
            _logs.CreateLogger("settings")
        );
    }

    private async Task _CommitAsync()
    {
        foreach (var callback in _afterCommit)
        {
            await callback();
        }

        _afterCommit.Clear();
    }

    private static string _CacheKey(string name)
    {
        return SettingValueCacheItem.CalculateCacheKey(name, _Provider, _Key);
    }
}
