// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Permissions;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute.ExceptionExtensions;

namespace Tests.Grants;

/// <summary>
/// After a commit the store brings each written grant entry to what the repository holds. When that fails, the entry
/// still holds the status the write replaced, so it must go: the next check then loads the committed status instead of
/// serving the old one until the entry expires.
/// </summary>
public sealed class PermissionGrantCacheInvalidationTests : TestBase
{
    private const string _ProviderName = "Role";
    private const string _ProviderKey = "admin";
    private const string _WritingTenant = "tenant-a";

    private static readonly string[] _Names = ["Users.Create", "Users.Delete"];

    private readonly InMemoryCache _rootCache = new(new FakeTimeProvider(), new InMemoryCacheOptions());
    private readonly IPermissionGrantRepository _repository = Substitute.For<IPermissionGrantRepository>();
    private readonly TestCurrentTenant _currentTenant = new();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();
    private readonly RecordingLoggerProvider _logs = new();
    private readonly List<Func<ValueTask>> _afterCommit = [];

    public PermissionGrantCacheInvalidationTests()
    {
        _unit.OnCompleted(Arg.Do<Func<ValueTask>>(_afterCommit.Add)).Returns(Substitute.For<IDisposable>());
    }

    [Fact]
    public async Task should_remove_every_synced_entry_when_the_sync_after_commit_cannot_read_the_store()
    {
        // given entries holding the statuses the write replaced, and a store read that fails after the commit
        var cache = new Cache<PermissionGrantCacheItem>(_rootCache);

        foreach (var name in _Names)
        {
            await cache.UpsertAsync(_CacheKey(name), new PermissionGrantCacheItem(true), null, AbortToken);
        }

        _repository
            .GetListAsync(
                Arg.Any<IReadOnlyCollection<string>>(),
                _ProviderName,
                _ProviderKey,
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("store down"));

        // when
        _SyncAfterCommit(cache);
        await _CommitAsync();

        // then the next check misses and loads the committed status from the store
        foreach (var name in _Names)
        {
            (await cache.GetAsync(_CacheKey(name), AbortToken)).HasValue.Should().BeFalse();
        }
    }

    [Fact]
    public async Task should_remove_the_entries_under_the_tenant_that_made_the_write()
    {
        // given a store read that fails after the commit, which completes under another tenant
        var cache = Substitute.For<ICache<PermissionGrantCacheItem>>();
        cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache down"));
        string? removedUnder = null;
        cache
            .RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                removedUnder = _currentTenant.Id;

                return ValueTask.FromResult(_Names.Length);
            });

        using (_currentTenant.Change(_WritingTenant))
        {
            _SyncAfterCommit(cache);
        }

        using var completingTenant = _currentTenant.Change("tenant-b");

        // when
        await _CommitAsync();

        // then
        removedUnder.Should().Be(_WritingTenant);
    }

    [Fact]
    public async Task should_log_both_failures_and_not_throw_when_the_cache_rejects_the_sync_and_the_removal()
    {
        // given a cache that fails every write
        var cache = Substitute.For<ICache<PermissionGrantCacheItem>>();
        cache
            .GetAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, CacheValue<PermissionGrantCacheItem>>(StringComparer.Ordinal));
        cache
            .TryInsertAsync(
                Arg.Any<string>(),
                Arg.Any<PermissionGrantCacheItem?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .ThrowsAsync(new InvalidOperationException("cache down"));
        cache
            .RemoveAllAsync(Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache still down"));
        _repository
            .GetListAsync(
                Arg.Any<IReadOnlyCollection<string>>(),
                _ProviderName,
                _ProviderKey,
                Arg.Any<CancellationToken>()
            )
            .Returns([]);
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
                (LogLevel.Warning, "FailedToInvalidateGrantCacheAfterCommit", "cache down"),
                (LogLevel.Error, "FailedToRemoveGrantCacheAfterFailedSync", "cache still down")
            );
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        _rootCache.Dispose();
        await base.DisposeAsyncCore();
    }

    private void _SyncAfterCommit(ICache<PermissionGrantCacheItem> cache)
    {
        PermissionGrantCacheInvalidation.SyncAfterCommit(
            _unit,
            cache,
            _repository,
            _currentTenant,
            _Names,
            _ProviderName,
            _ProviderKey,
            TimeSpan.FromMinutes(5),
            _logs.CreateLogger("permissions")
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
        return PermissionGrantCacheItem.CalculateCacheKey(name, _ProviderName, _ProviderKey);
    }
}
