// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Headless.Encryption;

/// <summary>
/// The unwrapped data keys of this process, by key id, plus the active key id of each (scope, kind). Entries expire
/// after <see cref="EncryptionOptions.KeyCacheDuration" />, so a key shredded, rotated, or retired on another host
/// stops being used here within that time; the cache holds at most <see cref="EncryptionOptions.KeyCacheSize" /> keys.
/// </summary>
/// <remarks>
/// Keys live only in process memory, never in a distributed cache. An evicted key is cleared once the last operation
/// using it has released it, so eviction never clears a key under a running encryption.
/// </remarks>
internal sealed class DataKeyCache(TimeProvider timeProvider, EncryptionOptions options)
    : IDataKeyCacheInvalidator,
        IDisposable
{
    private readonly ConcurrentDictionary<Guid, DataKeyEntry> _keys = new();
    private readonly ConcurrentDictionary<(string Scope, DataKeyKind Kind), ActiveKey> _active = new();
    private readonly ConcurrentDictionary<(string Scope, DataKeyKind Kind), CachedVersions> _versions = new();

    // Serialize publication with invalidation so an old load cannot replace a newer entry, even briefly.
    // Cache hits and the store and key-service calls stay outside the lock.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, long> _shreddedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Scope, DataKeyKind Kind), long> _activeInvalidatedAt = [];
    private readonly Dictionary<(string Scope, DataKeyKind Kind), long> _versionsInvalidatedAt = [];
    private long _clearedAt;
    private long _generation;

    public int Count => _keys.Count;

    /// <summary>Gets the invalidation generation before the store read whose result will be cached.</summary>
    public long Generation => Volatile.Read(ref _generation);

    /// <summary>Takes a lease on a cached, unexpired key.</summary>
    public DataKeyLease? TryAcquire(Guid keyId)
    {
        if (!_keys.TryGetValue(keyId, out var entry))
        {
            return null;
        }

        if (entry.ExpiresAt <= timeProvider.GetUtcNow())
        {
            _Evict(keyId, entry);

            return null;
        }

        return entry.TryAcquire();
    }

    /// <summary>
    /// Caches <paramref name="key" />, which the cache now owns and clears on eviction, and returns a lease on it; or
    /// clears it and returns <see langword="null" /> when its scope was shredded or the cache cleared after
    /// <paramref name="generation" /> was read.
    /// </summary>
    public DataKeyLease? Add(StoredDataKey stored, byte[] key, long generation)
    {
        lock (_gate)
        {
            if (_InvalidatedSince(stored.Scope, generation))
            {
                CryptographicOperations.ZeroMemory(key);

                return null;
            }

            Forget(stored.KeyId);
            if (_keys.Count >= options.KeyCacheSize)
            {
                _Trim();
            }

            // Acquire before publishing so a concurrent eviction cannot clear the key under this caller.
            var entry = new DataKeyEntry(stored, key, timeProvider.GetUtcNow() + options.KeyCacheDuration);
            var lease = entry.TryAcquire();
            _keys[stored.KeyId] = entry;

            return lease;
        }
    }

    public Guid? GetActive(string scope, DataKeyKind kind) => _GetActiveEntry(scope, kind)?.KeyId;

    public int? GetActiveVersion(string scope, DataKeyKind kind) => _GetActiveEntry(scope, kind)?.Version;

    public void SetActive(string scope, DataKeyKind kind, Guid keyId, int version, long generation)
    {
        lock (_gate)
        {
            var now = timeProvider.GetUtcNow();

            if (
                !_InvalidatedSince(scope, generation)
                && (
                    !_activeInvalidatedAt.TryGetValue((scope, kind), out var invalidatedAt)
                    || generation >= invalidatedAt
                )
                && (
                    !_active.TryGetValue((scope, kind), out var existing)
                    || existing.ExpiresAt <= now
                    || version >= existing.Version
                )
            )
            {
                _active[(scope, kind)] = new ActiveKey(keyId, version, now + options.KeyCacheDuration);
            }
        }
    }

    public void ForgetActive(string scope, DataKeyKind kind)
    {
        lock (_gate)
        {
            _activeInvalidatedAt[(scope, kind)] = Interlocked.Increment(ref _generation);
            _active.TryRemove((scope, kind), out _);
        }
    }

    public Guid[]? GetVersions(string scope, DataKeyKind kind)
    {
        if (!_versions.TryGetValue((scope, kind), out var cached))
        {
            return null;
        }

        if (cached.ExpiresAt <= timeProvider.GetUtcNow())
        {
            _versions.TryRemove(KeyValuePair.Create((scope, kind), cached));

            return null;
        }

        return cached.KeyIds;
    }

    public void SetVersions(string scope, DataKeyKind kind, Guid[] keyIds, long generation)
    {
        lock (_gate)
        {
            if (
                !_InvalidatedSince(scope, generation)
                && (
                    !_versionsInvalidatedAt.TryGetValue((scope, kind), out var invalidatedAt)
                    || generation >= invalidatedAt
                )
            )
            {
                _versions[(scope, kind)] = new CachedVersions(
                    keyIds,
                    timeProvider.GetUtcNow() + options.KeyCacheDuration
                );
            }
        }
    }

    public void ForgetVersions(string scope, DataKeyKind kind)
    {
        lock (_gate)
        {
            _versionsInvalidatedAt[(scope, kind)] = Interlocked.Increment(ref _generation);
            _versions.TryRemove((scope, kind), out _);
        }
    }

    /// <summary>Evicts one key, such as a retired version.</summary>
    public void Forget(Guid keyId)
    {
        if (_keys.TryGetValue(keyId, out var entry))
        {
            _Evict(keyId, entry);
        }
    }

    /// <summary>Forgets every key and active id of <paramref name="scope" />.</summary>
    public void ForgetScope(string scope)
    {
        lock (_gate)
        {
            _shreddedAt[scope] = Interlocked.Increment(ref _generation);

            foreach (var (keyId, entry) in _keys)
            {
                if (string.Equals(entry.Scope, scope, StringComparison.Ordinal))
                {
                    _Evict(keyId, entry);
                }
            }

            foreach (var kind in Enum.GetValues<DataKeyKind>())
            {
                _active.TryRemove((scope, kind), out _);
                _versions.TryRemove((scope, kind), out _);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _clearedAt = Interlocked.Increment(ref _generation);
            _shreddedAt.Clear();
            _activeInvalidatedAt.Clear();
            _versionsInvalidatedAt.Clear();
            _active.Clear();
            _versions.Clear();

            foreach (var (keyId, entry) in _keys)
            {
                _Evict(keyId, entry);
            }
        }
    }

    public void Dispose() => Clear();

    private bool _InvalidatedSince(string scope, long generation) =>
        generation < _clearedAt || (_shreddedAt.TryGetValue(scope, out var shreddedAt) && generation < shreddedAt);

    private void _Evict(Guid keyId, DataKeyEntry entry)
    {
        // Only the caller that removes the entry drops the cache's reference, so it is dropped exactly once.
        if (_keys.TryRemove(KeyValuePair.Create(keyId, entry)))
        {
            entry.Release();
        }
    }

    private void _Trim()
    {
        var now = timeProvider.GetUtcNow();
        var entries = _keys.ToArray();

        foreach (var (keyId, entry) in entries.Where(e => e.Value.ExpiresAt <= now))
        {
            _Evict(keyId, entry);
        }

        var excess = _keys.Count - options.KeyCacheSize + 1;

        if (excess <= 0)
        {
            return;
        }

        // The keys closest to expiry were cached first, so they go first.
        foreach (var (keyId, entry) in entries.OrderBy(e => e.Value.ExpiresAt).Take(excess))
        {
            _Evict(keyId, entry);
        }
    }

    private ActiveKey? _GetActiveEntry(string scope, DataKeyKind kind)
    {
        if (!_active.TryGetValue((scope, kind), out var active))
        {
            return null;
        }

        if (active.ExpiresAt <= timeProvider.GetUtcNow())
        {
            _active.TryRemove(KeyValuePair.Create((scope, kind), active));

            return null;
        }

        return active;
    }

    private sealed record ActiveKey(Guid KeyId, int Version, DateTimeOffset ExpiresAt);

    private sealed record CachedVersions(Guid[] KeyIds, DateTimeOffset ExpiresAt);
}

/// <summary>One cached, unwrapped data key, reference-counted so it is cleared only when nothing uses it.</summary>
internal sealed class DataKeyEntry(StoredDataKey stored, byte[] key, DateTimeOffset expiresAt)
{
    // One reference belongs to the cache; each lease adds one.
    private int _references = 1;

    public Guid KeyId { get; } = stored.KeyId;

    public string Scope { get; } = stored.Scope;

    public DataKeyKind Kind { get; } = stored.Kind;

    public int Version { get; } = stored.Version;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    public ReadOnlySpan<byte> Key => key;

    public DataKeyLease? TryAcquire()
    {
        while (true)
        {
            var current = Volatile.Read(ref _references);

            if (current == 0)
            {
                return null;
            }

            if (Interlocked.CompareExchange(ref _references, current + 1, current) == current)
            {
                return new DataKeyLease(this);
            }
        }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0)
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}

/// <summary>A use of one cached data key; disposing it releases the key.</summary>
internal sealed class DataKeyLease(DataKeyEntry entry) : IDisposable
{
    private int _disposed;

    public Guid KeyId => entry.KeyId;

    public string Scope => entry.Scope;

    public DataKeyKind Kind => entry.Kind;

    public int Version => entry.Version;

    public ReadOnlySpan<byte> Key => entry.Key;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            entry.Release();
        }
    }
}
