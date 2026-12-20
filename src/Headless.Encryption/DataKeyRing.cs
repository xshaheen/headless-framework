// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Headless.Checks;
using Microsoft.Extensions.Logging;

namespace Headless.Encryption;

/// <summary>
/// Finds data keys for the encryptor and the manager: from the cache, else from the store, unwrapped by the
/// key-encryption key. Creates a scope's first key on demand, race-safe across hosts.
/// </summary>
#pragma warning disable CA2000 // False positive: every lease taken here is returned, so the caller owns and disposes it.
internal sealed class DataKeyRing(
    IDataKeyStore store,
    KeyEncryptionKeyProviders providers,
    DataKeyCache cache,
    ILogger<DataKeyRing> logger
)
{
    // A key cached between the store read and the lease can only be gone again if it was evicted in that window;
    // a few rounds always suffice.
    private const int _MaxAcquireRounds = 3;

    // Concurrent misses for one key share one unwrap, so a burst of requests for a cold tenant costs one KMS call.
    private readonly ConcurrentDictionary<Guid, Lazy<Task<StoredDataKey>>> _loading = new();

    public async ValueTask<int?> GetActiveVersionAsync(
        string scope,
        DataKeyKind kind,
        CancellationToken cancellationToken
    )
    {
        var stored = await store.GetActiveAsync(scope, kind, cancellationToken).ConfigureAwait(false);

        return stored?.Version;
    }

    public int? TryGetCachedActiveVersion(string scope, DataKeyKind kind) => cache.GetActiveVersion(scope, kind);

    public async ValueTask<DataKeyLease?> TryGetVersionAsync(
        string scope,
        DataKeyKind kind,
        int version,
        CancellationToken cancellationToken
    )
    {
        for (var round = 0; round < _MaxAcquireRounds; round++)
        {
            // Check membership on every call. Another host can retire a version while its key is still cached here.
            var generation = cache.Generation;
            var stored = await store.GetVersionAsync(scope, kind, version, cancellationToken).ConfigureAwait(false);

            if (stored is null)
            {
                return null;
            }

            var lease = cache.TryAcquire(stored.KeyId)
                ?? await _LoadAsync(stored, generation, cancellationToken).ConfigureAwait(false);

            if (lease is null)
            {
                continue;
            }

            // A cached key id must not authenticate a row moved or renumbered since it was unwrapped.
            if (
                lease.Version != version
                || lease.Kind != kind
                || !string.Equals(lease.Scope, scope, StringComparison.Ordinal)
            )
            {
                lease.Dispose();

                throw new CryptographicException(
                    "The cached key does not match the requested scope, kind and version."
                );
            }

            return lease;
        }

        throw new InvalidOperationException("The requested key was repeatedly evicted while it was being read.");
    }

    /// <summary>
    /// Leases the active key of a scope and kind, creating version 1 when the scope has none. A shredded scope is
    /// reopened only when <paramref name="reopenShreddedScope" /> is set; otherwise it throws
    /// <see cref="DataKeyScopeShreddedException" />.
    /// </summary>
    public async ValueTask<DataKeyLease> GetOrCreateActiveAsync(
        string scope,
        DataKeyKind kind,
        bool reopenShreddedScope,
        CancellationToken cancellationToken
    )
    {
        for (var round = 0; round < _MaxAcquireRounds; round++)
        {
            if (cache.GetActive(scope, kind) is { } cachedId && cache.TryAcquire(cachedId) is { } cached)
            {
                return cached;
            }

            // Read before the store, so a shred on this host after this point keeps what is read out of the cache.
            var generation = cache.Generation;
            var stored = await store.GetActiveAsync(scope, kind, cancellationToken).ConfigureAwait(false);

            if (stored is null)
            {
                var created = await TryCreateAsync(scope, kind, version: 1, reopenShreddedScope, cancellationToken)
                    .ConfigureAwait(false);

                if (created is not null)
                {
                    return created;
                }

                // Another host inserted version 1 first, or a shred removed the new key; read the store again.
                continue;
            }

            if (await _LoadAsync(stored, generation, cancellationToken).ConfigureAwait(false) is { } loaded)
            {
                cache.SetActive(scope, kind, stored.KeyId, stored.Version, generation);

                return loaded;
            }
        }

        throw new InvalidOperationException(
            $"The active {kind} data key of scope '{scope}' could not be read after {_MaxAcquireRounds} attempts; it "
                + "was deleted while it was being read."
        );
    }

    /// <summary>Leases the active key of a scope and kind, or returns <see langword="null" /> when it has none.</summary>
    public async ValueTask<DataKeyLease?> TryGetActiveAsync(
        string scope,
        DataKeyKind kind,
        CancellationToken cancellationToken
    )
    {
        for (var round = 0; round < _MaxAcquireRounds; round++)
        {
            if (cache.GetActive(scope, kind) is { } cachedId && cache.TryAcquire(cachedId) is { } cached)
            {
                return cached;
            }

            var generation = cache.Generation;
            var stored = await store.GetActiveAsync(scope, kind, cancellationToken).ConfigureAwait(false);

            if (stored is null)
            {
                return null;
            }

            // Null here means the entry was evicted between caching and leasing, not that the key is missing.
            if (await _LoadAsync(stored, generation, cancellationToken).ConfigureAwait(false) is { } loaded)
            {
                cache.SetActive(scope, kind, stored.KeyId, stored.Version, generation);

                return loaded;
            }
        }

        return null;
    }

    /// <summary>
    /// Leases every stored version of a scope's key of <paramref name="kind" />, newest first; empty when the scope has
    /// none. Non-empty version lists are cached for <see cref="EncryptionOptions.KeyCacheDuration" /> and invalidated
    /// on local rotation, retirement, shred, or <see cref="IDataKeyCacheInvalidator.Clear" />.
    /// </summary>
    public async ValueTask<IReadOnlyList<DataKeyLease>> LeaseVersionsAsync(
        string scope,
        DataKeyKind kind,
        CancellationToken cancellationToken
    )
    {
        if (cache.GetVersions(scope, kind) is { } cachedIds && _TryAcquireAll(cachedIds) is { } cachedLeases)
        {
            return cachedLeases;
        }

        var generation = cache.Generation;
        var stored = await store.ListScopeAsync(scope, cancellationToken).ConfigureAwait(false);
        var ordered = stored.Where(k => k.Kind == kind).OrderByDescending(static k => k.Version).ToList();
        var leases = new List<DataKeyLease>(ordered.Count);

        try
        {
            foreach (var key in ordered)
            {
                for (var round = 0; round < _MaxAcquireRounds; round++)
                {
                    // Null means the key was evicted between caching and leasing, or shredded on this host since the
                    // store read; a shredded key is skipped once the rounds run out.
                    var lease = cache.TryAcquire(key.KeyId)
                        ?? await _LoadAsync(key, generation, cancellationToken).ConfigureAwait(false);

                    if (lease is not null)
                    {
                        leases.Add(lease);

                        break;
                    }
                }
            }
        }
        catch
        {
            foreach (var lease in leases)
            {
                lease.Dispose();
            }

            throw;
        }

        // Only cache when every version was leased (none were shredded/evicted mid-load) and the scope has at least
        // one key; an empty scope stays uncached so a newly provisioned tenant on another host is visible immediately.
        if (leases.Count > 0 && leases.Count == ordered.Count)
        {
            var keyIds = new Guid[leases.Count];

            for (var i = 0; i < leases.Count; i++)
            {
                keyIds[i] = leases[i].KeyId;
            }

            cache.SetVersions(scope, kind, keyIds, generation);
            cache.SetActive(scope, kind, leases[0].KeyId, leases[0].Version, generation);
        }

        return leases;
    }

    private List<DataKeyLease>? _TryAcquireAll(Guid[] keyIds)
    {
        var leases = new List<DataKeyLease>(keyIds.Length);

        foreach (var keyId in keyIds)
        {
            if (cache.TryAcquire(keyId) is not { } lease)
            {
                foreach (var acquired in leases)
                {
                    acquired.Dispose();
                }

                return null;
            }

            leases.Add(lease);
        }

        return leases;
    }

    /// <summary>Returns the id of the active key of a scope and kind, or <see langword="null" /> when it has none.</summary>
    public async ValueTask<Guid?> GetActiveIdAsync(string scope, DataKeyKind kind, CancellationToken cancellationToken)
    {
        if (cache.GetActive(scope, kind) is { } cachedId)
        {
            return cachedId;
        }

        var generation = cache.Generation;
        var stored = await store.GetActiveAsync(scope, kind, cancellationToken).ConfigureAwait(false);

        if (stored is null)
        {
            return null;
        }

        cache.SetActive(scope, kind, stored.KeyId, stored.Version, generation);

        return stored.KeyId;
    }

    /// <summary>Leases a key by id, or returns <see langword="null" /> when no key has the id.</summary>
    public async ValueTask<DataKeyLease?> TryGetAsync(Guid keyId, CancellationToken cancellationToken)
    {
        for (var round = 0; round < _MaxAcquireRounds; round++)
        {
            if (cache.TryAcquire(keyId) is { } cached)
            {
                return cached;
            }

            var generation = cache.Generation;
            var stored = await store.GetAsync(keyId, cancellationToken).ConfigureAwait(false);

            if (stored is null)
            {
                return null;
            }

            if (await _LoadAsync(stored, generation, cancellationToken).ConfigureAwait(false) is { } loaded)
            {
                return loaded;
            }
        }

        return null;
    }

    /// <summary>
    /// Unwraps a stored key with the provider that wrapped it: the active one, or a previous one kept for migration.
    /// The caller owns and clears the result.
    /// </summary>
    public async ValueTask<byte[]> UnwrapAsync(StoredDataKey stored, CancellationToken cancellationToken)
    {
        var kek = providers.Find(stored.KekProvider)
            ?? throw new InvalidOperationException(
                $"Data key {stored.KeyId} was wrapped by the '{stored.KekProvider}' key-encryption-key provider, which "
                    + $"is not configured (the active provider is '{providers.Active.Name}'). Register it with "
                    + "KeepPreviousKeyEncryptionKey until RewrapAsync has moved its keys."
            );

        var key = await kek.UnwrapAsync(stored.WrappedKey, Context(stored), cancellationToken).ConfigureAwait(false);

        if (key.Length != FieldCipher.KeyLength)
        {
            CryptographicOperations.ZeroMemory(key);

            throw new CryptographicException(
                $"The '{kek.Name}' key-encryption-key provider unwrapped data key {stored.KeyId} to {key.Length} "
                    + $"bytes; a data key is {FieldCipher.KeyLength} bytes."
            );
        }

        return key;
    }

    /// <summary>
    /// Generates, wraps, and inserts the key <paramref name="version" /> of a scope and kind, caching it as the active
    /// key. Returns a lease on it, or <see langword="null" /> when another writer took that version first or a shred on
    /// this host removed it meanwhile.
    /// </summary>
    /// <exception cref="DataKeyScopeShreddedException">
    /// The scope is shredded and <paramref name="reopenShreddedScope" /> is <see langword="false" />.
    /// </exception>
    public async ValueTask<DataKeyLease?> TryCreateAsync(
        string scope,
        DataKeyKind kind,
        int version,
        bool reopenShreddedScope,
        CancellationToken cancellationToken
    )
    {
        var generation = cache.Generation;
        var key = RandomNumberGenerator.GetBytes(FieldCipher.KeyLength);

        try
        {
            var keyId = Guid.CreateVersion7();
            var context = new KeyWrapContext
            {
                Scope = scope,
                KeyId = keyId,
                Kind = kind,
                Version = version,
            };
            var kek = providers.Active;
            var wrapped = await kek.WrapAsync(key, context, cancellationToken).ConfigureAwait(false);
            var stored = new StoredDataKey
            {
                KeyId = keyId,
                Scope = scope,
                Kind = kind,
                Version = version,
                KekProvider = Argument.HasMaxLength(kek.Name, DataKeyFieldLimits.KekProviderMaxLength),
                WrappedKey = wrapped,
            };

            var result = await store
                .TryInsertAsync(stored, reopenShreddedScope, cancellationToken)
                .ConfigureAwait(false);

            if (result != DataKeyInsertResult.Inserted)
            {
                CryptographicOperations.ZeroMemory(key);

                return result == DataKeyInsertResult.ScopeShredded
                    ? throw new DataKeyScopeShreddedException(scope)
                    : null;
            }

            logger.LogDataKeyCreated(kind, keyId, version, scope);
            cache.ForgetVersions(scope, kind);

            // The cache now owns the array and clears it on eviction, or at once when a shred on this host began after the generation was read.
            var lease = cache.Add(stored, key, generation);

            if (lease is not null)
            {
                cache.SetActive(scope, kind, keyId, version, generation);
            }

            return lease;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);

            throw;
        }
    }

    private async ValueTask<DataKeyLease?> _LoadAsync(
        StoredDataKey stored,
        long generation,
        CancellationToken cancellationToken
    )
    {
        // The shared unwrap runs uncancelled: one caller giving up must not fail the others waiting on it, so a
        // canceled caller only stops waiting.
        var loading = _loading.GetOrAdd(
            stored.KeyId,
            static (_, state) =>
                new Lazy<Task<StoredDataKey>>(() => state.Ring._UnwrapIntoCacheAsync(state.Stored, state.Generation)),
            (Ring: this, Stored: stored, Generation: generation)
        );

        try
        {
            var loaded = await loading.Value.WaitAsync(cancellationToken).ConfigureAwait(false);

            return cache.TryAcquire(loaded.KeyId);
        }
        finally
        {
            _loading.TryRemove(KeyValuePair.Create(stored.KeyId, loading));
        }
    }

    private async Task<StoredDataKey> _UnwrapIntoCacheAsync(StoredDataKey stored, long generation)
    {
        var key = await UnwrapAsync(stored, CancellationToken.None).ConfigureAwait(false);

        // The cache owns the array from here, and refuses it when a shred on this host began after the store read;
        // the lease is only needed to publish the entry.
        using var lease = cache.Add(stored, key, generation);

        return stored;
    }

    public static KeyWrapContext Context(StoredDataKey stored) =>
        new()
        {
            Scope = stored.Scope,
            KeyId = stored.KeyId,
            Kind = stored.Kind,
            Version = stored.Version,
        };
}
#pragma warning restore CA2000
