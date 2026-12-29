// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Features;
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
public sealed class FeatureValueCacheInvalidationTests : TestBase
{
    private const string _Provider = "Tenant";
    private const string _Key = "tenant-a";

    private static readonly string[] _Names = ["A", "B"];

    private readonly InMemoryCache _cache = new(new FakeTimeProvider(), new InMemoryCacheOptions());
    private readonly IFeatureValueRecordRepository _repository = Substitute.For<IFeatureValueRecordRepository>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();
    private readonly RecordingLoggerProvider _logs = new();
    private readonly List<Func<ValueTask>> _afterCommit = [];

    public FeatureValueCacheInvalidationTests()
    {
        _unit.OnCompleted(Arg.Do<Func<ValueTask>>(_afterCommit.Add)).Returns(Substitute.For<IDisposable>());
    }

    [Fact]
    public async Task should_remove_every_synced_entry_when_the_sync_after_commit_cannot_read_the_store()
    {
        // given entries holding the values the write replaced, and a store read that fails after the commit
        foreach (var name in _Names)
        {
            await _cache.UpsertAsync(_CacheKey(name), new FeatureValueCacheItem("old"), null, AbortToken);
        }

        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), _Provider, _Key, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("store down"));

        // when
        _SyncAfterCommit(_cache);
        await _CommitAsync();

        // then the next read misses and loads the committed value from the store
        foreach (var name in _Names)
        {
            (await _cache.GetAsync<FeatureValueCacheItem>(_CacheKey(name), AbortToken)).HasValue.Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_log_both_failures_and_not_throw_when_the_cache_rejects_the_sync_and_the_removal()
    {
        // given a cache that fails every write
        var cache = Substitute.For<ICache>();
        cache
            .GetAllAsync<FeatureValueCacheItem>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, CacheValue<FeatureValueCacheItem>>(StringComparer.Ordinal));
        cache
            .TryInsertAllAsync(
                Arg.Any<IDictionary<string, FeatureValueCacheItem>>(),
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
                (LogLevel.Warning, "FailedToInvalidateFeatureCacheAfterCommit", "cache down"),
                (LogLevel.Error, "FailedToRemoveFeatureCacheAfterFailedSync", "cache still down")
            );
    }

    [Fact]
    public async Task should_rethrow_the_sync_fault_and_log_the_removal_failure_when_a_throwing_sync_cannot_remove()
    {
        // given a store read that fails and a cache that then rejects the removal
        var cache = Substitute.For<ICache>();
        cache
            .GetAllAsync<FeatureValueCacheItem>(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, CacheValue<FeatureValueCacheItem>>(StringComparer.Ordinal));
        cache
            .RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache down"));
        _repository
            .GetListAsync(Arg.Any<HashSet<string>>(), _Provider, _Key, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("store down"));

        // when
        var act = async () =>
            await FeatureValueCacheInvalidation.SyncOrRemoveThenThrowAsync(
                cache,
                _repository,
                _Names,
                _Provider,
                _Key,
                _logs.CreateLogger("features")
            );

        // then the caller sees the store fault, not the removal's, and the removal failure is logged
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("store down");
        _logs
            .Entries.Select(entry => (entry.Level, entry.EventId.Name, entry.Exception?.Message))
            .Should()
            .Equal((LogLevel.Error, "FailedToRemoveFeatureCacheAfterFailedSync", "cache down"));
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _cache.Dispose();
        await base.DisposeAsyncCore();
    }

    private void _SyncAfterCommit(ICache cache)
    {
        FeatureValueCacheInvalidation.SyncAfterCommit(
            _unit,
            cache,
            _repository,
            _Names,
            _Provider,
            _Key,
            _logs.CreateLogger("features")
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

    [Fact]
    public void should_distinguish_null_empty_and_delimiter_bearing_feature_cache_keys()
    {
        // when
        var nullKey = FeatureValueCacheItem.CalculateCacheKey("Reports", "Tenant", null);
        var emptyKey = FeatureValueCacheItem.CalculateCacheKey("Reports", "Tenant", "");
        var first = FeatureValueCacheItem.CalculateCacheKey("Y", "Tenant", "t1,name:X");
        var second = FeatureValueCacheItem.CalculateCacheKey("X,name:Y", "Tenant", "t1");

        // then
        nullKey.Should().NotBe(emptyKey);
        first.Should().NotBe(second);
        FeatureValueCacheItem.GetFeatureNameFromCacheKey(nullKey).Should().Be("Reports");
        FeatureValueCacheItem.GetFeatureNameFromCacheKey(emptyKey).Should().Be("Reports");
        FeatureValueCacheItem.GetFeatureNameFromCacheKey(first).Should().Be("Y");
        FeatureValueCacheItem.GetFeatureNameFromCacheKey(second).Should().Be("X,name:Y");
        FeatureValueCacheItem.GetFeatureNameFromCacheKey("invalid").Should().BeNull();
    }

    private static string _CacheKey(string name)
    {
        return FeatureValueCacheItem.CalculateCacheKey(name, _Provider, _Key);
    }
}
