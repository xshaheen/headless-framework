// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Cryptography;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Encryption;

internal sealed class DataKeyManager(
    DataKeyRing ring,
    IDataKeyStore store,
    IKeyEncryptionKeyProvider kek,
    DataKeyCache cache,
    IServiceScopeFactory scopeFactory,
    IOptions<EncryptionOptions> options,
    ILogger<DataKeyManager> logger
) : IDataKeyManager
{
    private const int _RewrapPageSize = 100;

    public async Task EnsureAsync(string scope, CancellationToken cancellationToken = default)
    {
        DataKeyScope.Validate(scope, nameof(scope));

        // The explicit call is the one place a shredded scope is reopened. It asks the store rather than the cache, which
        // can still name a key that another host shredded within the cache duration.
        foreach (var kind in Enum.GetValues<DataKeyKind>())
        {
            cache.ForgetActive(scope, kind);

            using var _ = await ring.GetOrCreateActiveAsync(scope, kind, reopenShreddedScope: true, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public async Task<Guid> RotateAsync(string scope, DataKeyKind kind, CancellationToken cancellationToken = default)
    {
        DataKeyScope.Validate(scope, nameof(scope));
        Argument.IsTrue(Enum.IsDefined(kind), $"Unknown data key kind {kind}.", nameof(kind));

        var keys = await store.ListScopeAsync(scope, cancellationToken).ConfigureAwait(false);
        var next = keys.Where(k => k.Kind == kind).Select(static k => k.Version).DefaultIfEmpty(0).Max() + 1;

        cache.ForgetActive(scope, kind);

        using (
            var created = await ring.TryCreateAsync(scope, kind, next, reopenShreddedScope: false, cancellationToken)
                .ConfigureAwait(false)
        )
        {
            if (created is not null)
            {
                return created.KeyId;
            }
        }

        // A concurrent rotation took the version first, or a shred on this host removed the new key; either way the
        // store now says what is active.
        var active = await store.GetActiveAsync(scope, kind, cancellationToken).ConfigureAwait(false)
            ?? throw new DataKeyScopeShreddedException(scope);

        return active.KeyId;
    }

    public async Task<int> RewrapAsync(CancellationToken cancellationToken = default)
    {
        // Learned from the first wrap: keys already under this KEK version are skipped without a KMS call.
        string? currentKekId = null;
        Guid? after = null;
        var rewrapped = 0;

        while (true)
        {
            var page = await store.ListAsync(after, _RewrapPageSize, cancellationToken).ConfigureAwait(false);

            foreach (var stored in page)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_IsCurrent(stored, currentKekId))
                {
                    continue;
                }

                var key = await ring.UnwrapAsync(stored, cancellationToken).ConfigureAwait(false);

                try
                {
                    var wrapped = await kek.WrapAsync(key, DataKeyRing.Context(stored), cancellationToken)
                        .ConfigureAwait(false);
                    currentKekId = wrapped.KekId;

                    if (
                        !_IsCurrent(stored, currentKekId)
                        && await store
                            .ReplaceWrappedKeyAsync(stored.KeyId, kek.Name, wrapped, cancellationToken)
                            .ConfigureAwait(false)
                    )
                    {
                        rewrapped++;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(key);
                }
            }

            if (page.Count < _RewrapPageSize)
            {
                break;
            }

            after = page[^1].KeyId;
        }

        logger.LogDataKeysRewrapped(rewrapped, currentKekId);

        return rewrapped;
    }

    public async Task<bool> RetireAsync(
        string scope,
        DataKeyKind kind,
        int version,
        CancellationToken cancellationToken = default
    )
    {
        DataKeyScope.Validate(scope, nameof(scope));
        Argument.IsTrue(
            kind == DataKeyKind.Lookup,
            "Only lookup keys retire: a data key is needed for as long as any value encrypted under it is.",
            nameof(kind)
        );
        Argument.IsPositive(version);

        var keys = await store.ListScopeAsync(scope, cancellationToken).ConfigureAwait(false);
        var versions = keys.Where(k => k.Kind == kind).ToList();

        if (versions.Find(k => k.Version == version) is not { } retired)
        {
            return false;
        }

        if (FindSupersedingVersion(versions, version) is not { } superseding)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Version {version} is the active {kind} key of the scope; rotate it before retiring it."
                )
            );
        }

        // Another host can still cache the superseded version as active until KeyCacheDuration elapses from the
        // rotation that superseded it, measured by the store's clock. Pre-check against the store clock before asking
        // guards so premature calls skip guard queries; the store enforces the same window atomically on delete.
        var keyCacheDuration = options.Value.KeyCacheDuration;
        var earliestRetryAt = GetEarliestRetryAt(superseding, keyCacheDuration);

        if (await store.GetUtcNowAsync(cancellationToken).ConfigureAwait(false) < earliestRetryAt)
        {
            throw new LookupKeyRetirementTooEarlyException(scope, version, earliestRetryAt);
        }

        // One scope for the count and the cleanup, so a guard over a scoped DbContext sees one unit of work.
        var guardScope = scopeFactory.CreateAsyncScope();

        await using (guardScope.ConfigureAwait(false))
        {
            var guards = guardScope.ServiceProvider.GetServices<ILookupKeyRetirementGuard>().ToList();
            var blocking = await CountBlockingAsync(guards, scope, version, cancellationToken).ConfigureAwait(false);

            if (blocking > 0)
            {
                throw new LookupKeyInUseException(scope, version, blocking);
            }

            // The store deletes only while a newer version exists and has aged past KeyCacheDuration on its own clock,
            // so a concurrent shred, retirement, or fast host clock cannot leave the scope without its active key or
            // retire a key whose cache window is still open.
            var deleteResult = await store
                .DeleteSupersededVersionAsync(scope, kind, version, keyCacheDuration, cancellationToken)
                .ConfigureAwait(false);

            if (deleteResult.Status == DataKeyDeleteSupersededStatus.TooEarly)
            {
                throw new LookupKeyRetirementTooEarlyException(
                    scope,
                    version,
                    deleteResult.EarliestRetryAt ?? earliestRetryAt
                );
            }

            if (deleteResult.Status != DataKeyDeleteSupersededStatus.Deleted)
            {
                return false;
            }

            cache.Forget(retired.KeyId);
            logger.LogDataKeyRetired(kind, retired.KeyId, version, scope);

            // Not cancellable: the version is already gone, so a guard skipped by a late cancellation would keep pointing
            // at it while the caller read the cancellation as "nothing happened".
            await _NotifyRetiredAsync(guards, scope, version).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Finds the earliest remaining version strictly greater than <paramref name="version" />: the rotation that
    /// superseded it (or the oldest surviving successor when intermediate versions were already retired).
    /// </summary>
    internal static StoredDataKey? FindSupersedingVersion(IReadOnlyList<StoredDataKey> versions, int version) =>
        versions.Where(k => k.Version > version).MinBy(static k => k.Version);

    /// <summary>Computes the earliest UTC instant at which retiring a superseded version may succeed.</summary>
    internal static DateTimeOffset GetEarliestRetryAt(StoredDataKey superseding, TimeSpan keyCacheDuration) =>
        superseding.CreatedAt.ToUniversalTime() + keyCacheDuration;

    /// <summary>
    /// Sums <see cref="ILookupKeyRetirementGuard.CountBlockingAsync" /> over <paramref name="guards" />, refusing a
    /// negative count: it would cancel out another guard's real rows and let a retirement through.
    /// </summary>
    internal static async Task<long> CountBlockingAsync(
        IReadOnlyList<ILookupKeyRetirementGuard> guards,
        string scope,
        int version,
        CancellationToken cancellationToken
    )
    {
        long blocking = 0;

        foreach (var guard in guards)
        {
            var count = await guard.CountBlockingAsync(scope, version, cancellationToken).ConfigureAwait(false);

            if (count < 0)
            {
                throw new InvalidOperationException(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{guard.GetType().FullName} counted {count} blocking rows; a retirement guard must return zero or more."
                    )
                );
            }

            blocking += count;
        }

        return blocking;
    }

    // Every guard hears of the retirement even when an earlier one fails: the version is already gone, and a guard
    // skipped here would keep pointing at it until someone noticed.
    private static async Task _NotifyRetiredAsync(List<ILookupKeyRetirementGuard> guards, string scope, int version)
    {
        List<Exception>? failures = null;

        foreach (var guard in guards)
        {
            try
            {
                await guard.RetiredAsync(scope, version, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031, EPC12 // False positive: each failure is collected and rethrown below, after every guard ran.
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
#pragma warning restore CA1031, EPC12
        }

        if (failures is not null)
        {
            throw new AggregateException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Lookup key version {version} of scope '{scope}' was retired, but {failures.Count} retirement guard(s) failed to clean up."
                ),
                failures
            );
        }
    }

    public async Task<int> ShredAsync(string scope, CancellationToken cancellationToken = default)
    {
        DataKeyScope.Validate(scope, nameof(scope));

        var deleted = await store.ShredScopeAsync(scope, cancellationToken).ConfigureAwait(false);
        cache.ForgetScope(scope);
        logger.LogDataKeysShredded(scope, deleted);

        return deleted;
    }

    public Task<bool> IsScopeShreddedAsync(string scope, CancellationToken cancellationToken = default)
    {
        DataKeyScope.Validate(scope, nameof(scope));

        return store.IsScopeShreddedAsync(scope, cancellationToken);
    }

    public Task<IReadOnlyList<string>> ListShreddedScopesAsync(CancellationToken cancellationToken = default) =>
        store.ListShreddedScopesAsync(cancellationToken);

    private bool _IsCurrent(StoredDataKey stored, string? currentKekId) =>
        currentKekId is not null
        && string.Equals(stored.KekProvider, kek.Name, StringComparison.Ordinal)
        && string.Equals(stored.WrappedKey.KekId, currentKekId, StringComparison.Ordinal);
}
