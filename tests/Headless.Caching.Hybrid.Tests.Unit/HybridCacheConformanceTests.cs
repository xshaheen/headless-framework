// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.Testing;

namespace Tests;

public sealed class HybridCacheConformanceTests : CacheConformanceTestsBase
{
    private readonly TimerSignalingFakeTimeProvider _clock = new();
    private readonly List<object> _disposables = [];

    protected override ICache CreateCache(string keyPrefix)
    {
        var l1Options = new InMemoryCacheOptions { CloneValues = true };
        var l1 = new InMemoryCache(_clock, l1Options);
        var l2Options = new InMemoryCacheOptions { CloneValues = true };
        var l2Inner = new InMemoryCache(_clock, l2Options);
        var l2 = new InMemoryRemoteCacheAdapter(l2Inner);
        var publisher = Substitute.For<IHybridCacheBackplane>();
        publisher
            .PublishAsync(Arg.Any<CacheInvalidationMessage>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.CompletedTask);

        var cache = new HybridCache(l1, l2, publisher, new HybridCacheOptions(), timeProvider: _clock);

        // The conformance base never disposes the cache it requests, so this fixture owns teardown.
        // Dispose the HybridCache before its backing L1/L2 stores (its dispose may drain into L2).
        _disposables.Add(cache);
        _disposables.Add(l1);
        _disposables.Add(l2Inner);

        return cache;
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var disposable in _disposables)
        {
            switch (disposable)
            {
                case IAsyncDisposable asyncDisposable:
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    break;
                case IDisposable syncDisposable:
                    syncDisposable.Dispose();
                    break;
            }
        }

        _disposables.Clear();
        await base.DisposeAsyncCore().ConfigureAwait(false);
    }

    protected override Task WatchForTimer(TimeSpan dueTime)
    {
        return _clock.WatchForTimer(dueTime);
    }

    protected override ValueTask AdvancePastExpirationAsync(TimeSpan expiration)
    {
        _clock.Advance(expiration + TimeSpan.FromMilliseconds(50));
        return ValueTask.CompletedTask;
    }

    protected override ValueTask AdvanceAsync(TimeSpan duration)
    {
        _clock.Advance(duration);
        return ValueTask.CompletedTask;
    }
}
