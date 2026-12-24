// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;

namespace Tests;

/// <summary>
/// <see cref="InMemoryRemoteCacheAdapter"/> that owns and disposes its backing <see cref="InMemoryCache"/>
/// (or wraps an externally owned backend when constructed with one).
/// </summary>
internal abstract class OwnedRemoteCacheAdapter : InMemoryRemoteCacheAdapter, IDisposable
{
    private readonly InMemoryCache _backend;
    private readonly bool _ownsBackend;

    protected OwnedRemoteCacheAdapter(TimeProvider timeProvider, InMemoryCacheOptions options)
    {
        _backend = new InMemoryCache(timeProvider, options);
        _ownsBackend = true;
    }

    protected OwnedRemoteCacheAdapter(InMemoryCache backend, bool ownsBackend = false)
    {
        _backend = backend;
        _ownsBackend = ownsBackend;
    }

    protected sealed override InMemoryCache Inner => _backend;

    public void Dispose()
    {
        if (_ownsBackend)
        {
            _backend.Dispose();
        }
    }
}
