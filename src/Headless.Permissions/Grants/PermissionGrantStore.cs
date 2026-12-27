// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.ExceptionServices;
using Headless.Caching;
using Headless.Checks;
using Headless.MultiTenancy;
using Headless.Threading;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Permissions;

internal sealed class PermissionGrantStore(
    IPermissionDefinitionManager permissionDefinitionManager,
    IPermissionGrantRepository repository,
    IGuidGenerator guidGenerator,
    ICache<PermissionGrantCacheItem> cache,
    ICurrentTenant currentTenant,
    IOptions<PermissionManagementOptions> managementOptions,
    ILogger<PermissionGrantStore> logger
) : IPermissionGrantStore
{
    private readonly IPermissionGrantRepository _repository = (
        repository as IPermissionGrantRepositoryForStore
    )?.ForStore(cache) ?? repository;

    private readonly TimeSpan _cacheExpiration = managementOptions.Value.GrantCacheExpiration;

    // Concurrent misses for one provider key share one load: the first caller reads the repository and fills the
    // cache, and the others re-read the cache it filled. A waiter only ever uses what the cache holds for its own key,
    // so the lock decides ordering, never results. Static, so the store needs no disposal; distinct stores and keys
    // merely share the striped lock table.
    private static readonly KeyedAsyncLock _LoadLock = new();

    /// <summary>How many times a write is planned when a concurrent writer changes its records mid-flight.</summary>
    private const int _MaxSaveAttempts = 3;

    private static void _EnsureKey(string? providerName, string? providerKey, string? name = null)
    {
        Argument.IsPortableKey(providerName);
        Argument.IsPortableKey(providerKey);
        Argument.IsPortableKey(name);
    }

    private static void _EnsureNames(IEnumerable<string> names)
    {
        foreach (var name in names)
        {
            Argument.IsPortableKey(name);
        }
    }

    public async Task<PermissionGrantStatus> IsGrantedAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey, name);

        var cacheKey = PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey);

        logger.LogGetCacheItem(cacheKey);

        var existValueCacheItem = await cache.GetAsync(cacheKey, cancellationToken).ConfigureAwait(false);

        if (existValueCacheItem.HasValue)
        {
            logger.LogPermissionFoundInCache(cacheKey);

            return PermissionGrantStatus.From(existValueCacheItem.Value?.IsGranted);
        }

        logger.LogPermissionNotFoundInCache(cacheKey);

        return await _CacheAllAndGetAsync(providerName, providerKey, name, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, PermissionGrantStatus>> IsGrantedAsync(
        IReadOnlyList<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(names);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(names);

        if (names.Count == 1)
        {
            var name = names[0];

            return new(StringComparer.Ordinal)
            {
                [name] = await IsGrantedAsync(name, providerName, providerKey, cancellationToken).ConfigureAwait(false),
            };
        }

        return await _GetCachedItemsAsync(names, providerName, providerKey, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Dictionary<string, Dictionary<string, PermissionGrantStatus>>> IsGrantedAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(names);
        Argument.IsNotNullOrEmpty(providerKeys);
        _EnsureKey(providerName, providerKey: null);
        _EnsureNames(names);
        _EnsureNames(providerKeys);

        // One cache read across every (name, key) pair, then one repository read for the misses: the shape
        // this replaces, one IsGrantedAsync call per key, cost one cache round-trip per target, and one
        // repository load per target with any miss.
        string[] distinctNames = [.. names.ToHashSet(StringComparer.Ordinal)];
        string[] distinctKeys = [.. providerKeys.ToHashSet(StringComparer.Ordinal)];

        // Each key is formatted once and read back by position, (key index * name count + name index), in the
        // miss grouping and the result passes below.
        var cacheKeys = new string[distinctNames.Length * distinctKeys.Length];

        for (var k = 0; k < distinctKeys.Length; k++)
        {
            for (var n = 0; n < distinctNames.Length; n++)
            {
                cacheKeys[(k * distinctNames.Length) + n] = PermissionGrantCacheItem.CalculateCacheKey(
                    distinctNames[n],
                    providerName,
                    distinctKeys[k]
                );
            }
        }

        var cacheItemsMap = await cache.GetAllAsync(cacheKeys, cancellationToken).ConfigureAwait(false);

        logger.LogGetCachedItems(cacheKeys);

        // Misses grouped per provider key, so the repository load can name the exact names that key lacks.
        var missedByKey = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        for (var k = 0; k < distinctKeys.Length; k++)
        {
            var providerKey = distinctKeys[k];

            for (var n = 0; n < distinctNames.Length; n++)
            {
                if (cacheItemsMap.TryGetValue(cacheKeys[(k * distinctNames.Length) + n], out var item) && item.HasValue)
                {
                    continue;
                }

                if (!missedByKey.TryGetValue(providerKey, out var missedNames))
                {
                    missedNames = [];
                    missedByKey[providerKey] = missedNames;
                }

                _ = missedNames.Add(distinctNames[n]);
            }
        }

        var newCacheItems =
            missedByKey.Count == 0
                ? [with(StringComparer.Ordinal)]
                : await _CacheSomeForKeysAsync(missedByKey, providerName, cancellationToken).ConfigureAwait(false);

        var result = new Dictionary<string, Dictionary<string, PermissionGrantStatus>>(
            distinctKeys.Length,
            StringComparer.Ordinal
        );

        for (var k = 0; k < distinctKeys.Length; k++)
        {
            var statuses = new Dictionary<string, PermissionGrantStatus>(distinctNames.Length, StringComparer.Ordinal);
            result[distinctKeys[k]] = statuses;

            for (var n = 0; n < distinctNames.Length; n++)
            {
                var name = distinctNames[n];
                var cacheKey = cacheKeys[(k * distinctNames.Length) + n];
                var item = newCacheItems.GetValueOrDefault(cacheKey)
                    ?? (cacheItemsMap.TryGetValue(cacheKey, out var cached) && cached.HasValue ? cached.Value : null);

                statuses[name] = PermissionGrantStatus.From(item?.IsGranted);
            }
        }

        return result;
    }

    /// <summary>Loads the missed (name, provider key) pairs from the repository in one read and caches them.</summary>
    private async Task<Dictionary<string, PermissionGrantCacheItem>> _CacheSomeForKeysAsync(
        Dictionary<string, HashSet<string>> missedByKey,
        string providerName,
        CancellationToken cancellationToken
    )
    {
        // Acquire locks in deterministic ordinal order across distinct provider keys so concurrent multi-key misses
        // with overlapping keys never deadlock against each other or against single-key misses.
        var orderedKeys = missedByKey.Keys.Order(StringComparer.Ordinal).ToArray();
        var locks = new KeyedAsyncLock.Releaser[orderedKeys.Length];
        var acquired = 0;

        try
        {
            for (var i = 0; i < orderedKeys.Length; i++)
            {
                locks[i] = await _LoadLock
                    .LockAsync($"{providerName}\n{orderedKeys[i]}", cancellationToken)
                    .ConfigureAwait(false);
                acquired++;
            }

            // Double-check the cache under the locks: another concurrent caller may have filled some or all misses.
            var missedCacheKeys = new List<string>();

            foreach (var (providerKey, missedNames) in missedByKey)
            {
                foreach (var name in missedNames)
                {
                    missedCacheKeys.Add(PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey));
                }
            }

            var recheckedMap = await cache.GetAllAsync(missedCacheKeys, cancellationToken).ConfigureAwait(false);
            var cacheItems = new Dictionary<string, PermissionGrantCacheItem>(
                missedCacheKeys.Count,
                StringComparer.Ordinal
            );
            var stillMissedByKey = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            foreach (var (providerKey, missedNames) in missedByKey)
            {
                foreach (var name in missedNames)
                {
                    var cacheKey = PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey);

                    if (recheckedMap.TryGetValue(cacheKey, out var cached) && cached.HasValue)
                    {
                        cacheItems[cacheKey] = cached.Value ?? new PermissionGrantCacheItem(isGranted: null);

                        continue;
                    }

                    if (!stillMissedByKey.TryGetValue(providerKey, out var namesForKey))
                    {
                        namesForKey = [with(StringComparer.Ordinal)];
                        stillMissedByKey[providerKey] = namesForKey;
                    }

                    _ = namesForKey.Add(name);
                }
            }

            if (stillMissedByKey.Count == 0)
            {
                return cacheItems;
            }

            var allMissedNames = stillMissedByKey.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);

            var definitions = await _GetDbPermissionsDefinitionsAsync([.. allMissedNames], cancellationToken)
                .ConfigureAwait(false);

            var dbPermissionGrants = await _repository
                .GetListAsync([.. allMissedNames], providerName, stillMissedByKey.Keys, cancellationToken)
                .ConfigureAwait(false);

            // (name, key) to IsGranted for every row the repository returned.
            var grantsLookup = new Dictionary<(string Name, string Key), bool>();

            foreach (var grant in dbPermissionGrants)
            {
                grantsLookup[(grant.Name, grant.ProviderKey)] = grant.IsGranted;
            }

            // Only defined permissions get a cache entry, same as the single-key path: an undefined name stays
            // uncached so it resolves fresh if its definition appears later.
            var definedNames = definitions.Select(d => d.Name).ToHashSet(StringComparer.Ordinal);

            logger.LogSettingCacheItems(definitions.Length);

            var itemsToFill = new Dictionary<string, PermissionGrantCacheItem>(StringComparer.Ordinal);

            foreach (var (providerKey, missedNames) in stillMissedByKey)
            {
                foreach (var name in missedNames)
                {
                    if (!definedNames.Contains(name))
                    {
                        continue;
                    }

                    // A row decides granted or prohibited; no row is undefined, and the cache stores that distinction.
                    bool? isGranted = grantsLookup.TryGetValue((name, providerKey), out var granted) ? granted : null;
                    var cacheKey = PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey);
                    var item = new PermissionGrantCacheItem(isGranted);
                    itemsToFill[cacheKey] = item;
                    cacheItems[cacheKey] = item;
                }
            }

            await _FillCacheAsync(itemsToFill, cancellationToken).ConfigureAwait(false);
            logger.LogFinishedSettingCacheItems(definitions.Length);

            return cacheItems;
        }
        finally
        {
            for (var i = acquired - 1; i >= 0; i--)
            {
                locks[i].Dispose();
            }
        }
    }

    public async Task<List<PermissionGrant>> GetAllGrantsAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey);

        var result = await _repository.GetListAsync(providerName, providerKey, cancellationToken).ConfigureAwait(false);

        return result.ConvertAll(x => new PermissionGrant(x.Name, x.IsGranted));
    }

    public async Task GrantAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey, name);

        await _SetAsync([name], providerName, providerKey, isGranted: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task GrantAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var distinctNames = _EnsureBatch(names, providerName, providerKey);

        await _SetAsync(distinctNames, providerName, providerKey, isGranted: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task RevokeAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey, name);

        await _SetAsync([name], providerName, providerKey, isGranted: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task RevokeAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var distinctNames = _EnsureBatch(names, providerName, providerKey);

        await _SetAsync(distinctNames, providerName, providerKey, isGranted: false, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> UnsetAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var distinctNames = _EnsureBatch(names, providerName, providerKey);

        var grants = await _repository
            .GetListAsync(distinctNames, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        if (grants.Count > 0)
        {
            await _repository.DeleteManyAsync(grants, cancellationToken).ConfigureAwait(false);
        }

        // Sync every requested name even when no rows exist, so retrying an unset whose earlier cache update failed
        // clears stale cached statuses.
        await _SyncCacheAfterWriteAsync(distinctNames, providerName, providerKey).ConfigureAwait(false);

        return grants.ConvertAll(x => x.Name);
    }

    public async Task<IReadOnlyList<string>> DeleteAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey);

        var grants = await _repository.GetListAsync(providerName, providerKey, cancellationToken).ConfigureAwait(false);
        var names = grants.ConvertAll(x => x.Name);

        if (grants.Count > 0)
        {
            await _repository.DeleteManyAsync(grants, cancellationToken).ConfigureAwait(false);

            // The delete is durable, so a caller that stops waiting must not leave its statuses cached.
            cancellationToken = CancellationToken.None;
            await _SyncCacheAfterWriteAsync(names, providerName, providerKey).ConfigureAwait(false);
        }

        await _SettleEntriesWithoutRowAsync(names, providerName, providerKey, definitions: null, cancellationToken)
            .ConfigureAwait(false);

        return names;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        var distinctKeys = _EnsureProviderKeys(providerName, providerKeys);

        if (distinctKeys.Count == 0)
        {
            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var grants = await _repository
            .GetListAsync(providerName, distinctKeys, cancellationToken)
            .ConfigureAwait(false);

        return await _DeleteGroupedAsync(grants, providerName, distinctKeys, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        _EnsureKey(providerName, providerKeyPrefix);

        var grants = await _repository
            .GetListByProviderKeyPrefixAsync(providerName, providerKeyPrefix, cancellationToken)
            .ConfigureAwait(false);

        return await _DeleteGroupedAsync(grants, providerName, settleKeys: null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<VersionedPermissionGrants> GetVersionedAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var distinctNames = _EnsureBatch(names, providerName, providerKey);

        // Not through the cache: the grants and the version must come from one read.
        var records = await _repository
            .GetListAsync(distinctNames, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var grants = new Dictionary<string, bool?>(distinctNames.Count, StringComparer.Ordinal);

        foreach (var name in distinctNames)
        {
            grants[name] = null;
        }

        foreach (var record in records)
        {
            grants[record.Name] = record.IsGranted;
        }

        return new VersionedPermissionGrants(
            grants,
            PermissionGrantVersion.Compute(providerName, providerKey, currentTenant.Id, distinctNames, records)
        );
    }

    public async Task<string> SetVersionedAsync(
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(grants);
        Argument.IsNotNull(expectedVersion);

        var names = _EnsureBatch([.. grants.Keys], providerName, providerKey);
        var tenantId = _WriteTenantId();

        var existing = await _repository
            .GetListAsync(names, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        // Checked here too, so a stale write fails before it opens a transaction.
        _EnsureVersion(
            PermissionGrantVersion.Compute(providerName, providerKey, tenantId, names, existing),
            expectedVersion
        );

        var (inserted, deleted) = _PlanVersionedChanges(grants, existing, providerName, providerKey, tenantId);

        var committedVersion = await _repository
            .SaveIfVersionAsync(names, providerName, providerKey, expectedVersion, inserted, deleted, cancellationToken)
            .ConfigureAwait(false);

        await _SyncCacheAfterWriteAsync(names, providerName, providerKey).ConfigureAwait(false);

        return committedVersion;
    }

    public async Task<string> SetVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(grants);
        Argument.IsNotNull(expectedVersion);

        var names = _EnsureBatch([.. grants.Keys], providerName, providerKey);
        var tenantId = _WriteTenantId();
        string version;

        try
        {
            // One attempt: a failed statement aborts the unit's transaction, so only the unit's owner can decide whether
            // to run the whole unit again.
            var existing = await _repository
                .GetListEnlistedAsync(unitOfWork, names, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false);

            // The repository checks the version again once it holds the group, but it cannot tell which rows the
            // changes were planned from. Rows that differ here and are restored before the hold would pass that later
            // check with a plan that no longer writes the requested values.
            _EnsureVersion(
                PermissionGrantVersion.Compute(providerName, providerKey, tenantId, names, existing),
                expectedVersion
            );

            var (inserted, deleted) = _PlanVersionedChanges(grants, existing, providerName, providerKey, tenantId);

            version = await _repository
                .SaveIfVersionEnlistedAsync(
                    unitOfWork,
                    names,
                    providerName,
                    providerKey,
                    expectedVersion,
                    inserted,
                    deleted,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception exception)
            when (!cancellationToken.IsCancellationRequested && RelationalFaults.IsConcurrencyConflict(exception))
        {
            // The failed statement may have ended the unit's transaction, so nothing can be read again to tell whether
            // the version changed. The caller reads the group again either way.
            throw new DBConcurrencyException("The permission grants changed after the version was read.", exception);
        }

        _SyncCacheAfterCommit(unitOfWork, names, providerName, providerKey);

        return version;
    }

    private static void _EnsureVersion(string currentVersion, string expectedVersion)
    {
        if (!string.Equals(currentVersion, expectedVersion, StringComparison.Ordinal))
        {
            throw new DBConcurrencyException("The permission grants changed after the version was read.");
        }
    }

    /// <summary>The records that bring each name from its stored state to the requested one.</summary>
    private (List<PermissionGrantRecord> Inserted, List<PermissionGrantRecord> Deleted) _PlanVersionedChanges(
        IReadOnlyDictionary<string, bool?> grants,
        List<PermissionGrantRecord> existing,
        string providerName,
        string providerKey,
        string? tenantId
    )
    {
        var deleted = new List<PermissionGrantRecord>();
        var inserted = new List<PermissionGrantRecord>();

        foreach (var (name, isGranted) in grants)
        {
            var record = existing.Find(x => string.Equals(x.Name, name, StringComparison.Ordinal));

            if (record is not null && record.IsGranted == isGranted)
            {
                continue;
            }

            if (record is not null)
            {
                deleted.Add(record);
            }

            if (isGranted is { } state)
            {
                inserted.Add(
                    new PermissionGrantRecord(guidGenerator.Create(), name, providerName, providerKey, state, tenantId)
                );
            }
        }

        return (inserted, deleted);
    }

    public async Task GrantEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        var distinctNames = _EnsureBatch(names, providerName, providerKey);

        await _SetEnlistedAsync(
                unitOfWork,
                distinctNames,
                providerName,
                providerKey,
                isGranted: true,
                _WriteTenantId(),
                cancellationToken
            )
            .ConfigureAwait(false);

        _SyncCacheAfterCommit(unitOfWork, distinctNames, providerName, providerKey);
    }

    public async Task RevokeEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        var distinctNames = _EnsureBatch(names, providerName, providerKey);

        await _SetEnlistedAsync(
                unitOfWork,
                distinctNames,
                providerName,
                providerKey,
                isGranted: false,
                _WriteTenantId(),
                cancellationToken
            )
            .ConfigureAwait(false);

        _SyncCacheAfterCommit(unitOfWork, distinctNames, providerName, providerKey);
    }

    public async Task<IReadOnlyList<string>> UnsetEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        var distinctNames = _EnsureBatch(names, providerName, providerKey);

        var grants = await _repository
            .GetListEnlistedAsync(unitOfWork, distinctNames, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        if (grants.Count > 0)
        {
            await _repository.DeleteManyEnlistedAsync(unitOfWork, grants, cancellationToken).ConfigureAwait(false);
        }

        _SyncCacheAfterCommit(unitOfWork, distinctNames, providerName, providerKey);

        return grants.ConvertAll(x => x.Name);
    }

    public async Task<IReadOnlyList<string>> DeleteEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        _EnsureKey(providerName, providerKey);

        var grants = await _repository
            .GetListEnlistedAsync(unitOfWork, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        if (grants.Count > 0)
        {
            await _repository.DeleteManyEnlistedAsync(unitOfWork, grants, cancellationToken).ConfigureAwait(false);
        }

        var names = grants.ConvertAll(x => x.Name);
        var tenantId = currentTenant.Id;
        var tenantName = currentTenant.Name;

        unitOfWork.OnCompleted(async () =>
        {
            using (currentTenant.Change(tenantId, tenantName))
            {
                if (names.Count > 0)
                {
                    await _SyncCacheAfterWriteAsync(names, providerName, providerKey).ConfigureAwait(false);
                }

                await _SettleEntriesWithoutRowAsync(
                        names,
                        providerName,
                        providerKey,
                        definitions: null,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
        });

        return names;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        var distinctKeys = _EnsureProviderKeys(providerName, providerKeys);

        if (distinctKeys.Count == 0)
        {
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted permission delete");

            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var grants = await _repository
            .GetListEnlistedAsync(unitOfWork, providerName, distinctKeys, cancellationToken)
            .ConfigureAwait(false);

        return await _DeleteGroupedEnlistedAsync(unitOfWork, grants, providerName, distinctKeys, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        _EnsureKey(providerName, providerKeyPrefix);

        var grants = await _repository
            .GetListByProviderKeyPrefixEnlistedAsync(unitOfWork, providerName, providerKeyPrefix, cancellationToken)
            .ConfigureAwait(false);

        return await _DeleteGroupedEnlistedAsync(unitOfWork, grants, providerName, settleKeys: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the cached statuses of several (name, provider, key) entries in one cache call, without loading misses.
    /// </summary>
    /// <remarks>
    /// A hit is exactly what the check methods return for that entry, so a caller may use it in place of such a call and
    /// fall back to it only on a miss.
    /// </remarks>
    internal ValueTask<IDictionary<string, CacheValue<PermissionGrantCacheItem>>> GetCachedAsync(
        IReadOnlyList<string> cacheKeys,
        CancellationToken cancellationToken
    )
    {
        logger.LogGetCachedItems(cacheKeys);

        return cache.GetAllAsync(cacheKeys, cancellationToken);
    }

    #region Helpers

    /// <summary>
    /// The tenant stamped on written grants. The repository lookup and the cache are both scoped to the current
    /// tenant, so the record must carry that same tenant: any other value writes a row the lookup never sees and leaves
    /// a cache entry that misreports it.
    /// </summary>
    private string? _WriteTenantId()
    {
        // SQL Server ignores trailing spaces when comparing keys, so a padded tenant id would share a tenant's rows. A
        // denial is as tenant-scoped as a grant, so every write path checks it before touching storage.
        return Argument.IsPortableKey(currentTenant.Id, paramName: "tenantId");
    }

    private static HashSet<string> _EnsureProviderKeys(string providerName, IReadOnlyCollection<string> providerKeys)
    {
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsNotNull(providerKeys);
        _EnsureKey(providerName, providerKey: null);

        var distinctKeys = new HashSet<string>(providerKeys.Count, StringComparer.Ordinal);

        foreach (var providerKey in providerKeys)
        {
            Argument.IsNotNullOrEmpty(providerKey, paramName: nameof(providerKeys));
            Argument.IsPortableKey(providerKey, paramName: nameof(providerKeys));
            distinctKeys.Add(providerKey);
        }

        return distinctKeys;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> _DeleteGroupedAsync(
        List<PermissionGrantRecord> grants,
        string providerName,
        IReadOnlyCollection<string>? settleKeys,
        CancellationToken cancellationToken
    )
    {
        var removedByKey = _GroupRemovedNames(grants);
        var keysToSettle = settleKeys ?? (IReadOnlyCollection<string>)removedByKey.Keys;

        if (grants.Count > 0)
        {
            await _repository.DeleteManyAsync(grants, cancellationToken).ConfigureAwait(false);

            // The delete is durable, so a caller that stops waiting must not leave its statuses cached.
            cancellationToken = CancellationToken.None;
        }

        if (keysToSettle.Count == 0)
        {
            return removedByKey;
        }

        var definitions = await _TryGetPermissionsForSettlementAsync(cancellationToken).ConfigureAwait(false);

        foreach (var providerKey in keysToSettle)
        {
            var removedNames = removedByKey.TryGetValue(providerKey, out var names) ? names : [];

            if (removedNames.Count > 0)
            {
                await _SyncCacheAfterWriteAsync(removedNames, providerName, providerKey).ConfigureAwait(false);
            }

            if (definitions is not null)
            {
                await _SettleEntriesWithoutRowAsync(
                        removedNames,
                        providerName,
                        providerKey,
                        definitions,
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
        }

        return removedByKey;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> _DeleteGroupedEnlistedAsync(
        IUnitOfWork unitOfWork,
        List<PermissionGrantRecord> grants,
        string providerName,
        IReadOnlyCollection<string>? settleKeys,
        CancellationToken cancellationToken
    )
    {
        var removedByKey = _GroupRemovedNames(grants);
        var keysToSettle = settleKeys ?? (IReadOnlyCollection<string>)removedByKey.Keys;

        if (grants.Count > 0)
        {
            await _repository.DeleteManyEnlistedAsync(unitOfWork, grants, cancellationToken).ConfigureAwait(false);
        }

        if (keysToSettle.Count == 0)
        {
            return removedByKey;
        }

        var tenantId = currentTenant.Id;
        var tenantName = currentTenant.Name;

        unitOfWork.OnCompleted(async () =>
        {
            using (currentTenant.Change(tenantId, tenantName))
            {
                var definitions = await _TryGetPermissionsForSettlementAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                foreach (var providerKey in keysToSettle)
                {
                    var removedNames = removedByKey.TryGetValue(providerKey, out var names) ? names : [];

                    if (removedNames.Count > 0)
                    {
                        await _SyncCacheAfterWriteAsync(removedNames, providerName, providerKey).ConfigureAwait(false);
                    }

                    if (definitions is not null)
                    {
                        await _SettleEntriesWithoutRowAsync(
                                removedNames,
                                providerName,
                                providerKey,
                                definitions,
                                CancellationToken.None
                            )
                            .ConfigureAwait(false);
                    }
                }
            }
        });

        return removedByKey;
    }

    private async Task<IReadOnlyList<PermissionDefinition>?> _TryGetPermissionsForSettlementAsync(
        CancellationToken cancellationToken
    )
    {
        try
        {
            return await permissionDefinitionManager.GetPermissionsAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Cache settlement faults are logged and never fail a durable delete.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            logger.LogFailedToCheckGrantCacheAfterDelete(exception);

            return null;
        }
    }

    /// <summary>
    /// Finishes an earlier scope delete that committed but could not reach the cache: syncs every defined permission
    /// outside <paramref name="settledNames"/> that still holds a status in cache, and fills absent entries as
    /// undefined in one bulk write so a hybrid cache with an unreachable or populated shared tier is also settled.
    /// Faults are logged and the affected entries removed, never thrown.
    /// </summary>
    private async Task _SettleEntriesWithoutRowAsync(
        IReadOnlyCollection<string> settledNames,
        string providerName,
        string providerKey,
        IReadOnlyList<PermissionDefinition>? definitions,
        CancellationToken cancellationToken
    )
    {
        definitions ??= await _TryGetPermissionsForSettlementAsync(cancellationToken).ConfigureAwait(false);

        if (definitions is null || definitions.Count == 0)
        {
            return;
        }

        var keys = definitions
            .Select(static definition => definition.Name)
            .Except(settledNames, StringComparer.Ordinal)
            .ToDictionary(
                name => PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey),
                StringComparer.Ordinal
            );

        if (keys.Count == 0)
        {
            return;
        }

        IDictionary<string, CacheValue<PermissionGrantCacheItem>> entries;

        try
        {
            entries = await cache.GetAllAsync(keys.Keys, cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Cache settlement faults are logged and never fail a durable delete.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            logger.LogFailedToInvalidateGrantCache(exception, keys.Count);
            await PermissionGrantCacheInvalidation
                .RemoveAsync(cache, [.. keys.Values], providerName, providerKey, logger)
                .ConfigureAwait(false);

            return;
        }

        var staleNames = new List<string>();
        var missingNames = new List<string>();
        var emptyItems = new Dictionary<string, PermissionGrantCacheItem>(StringComparer.Ordinal);

        foreach (var (key, name) in keys)
        {
            if (!entries.TryGetValue(key, out var entry) || !entry.HasValue)
            {
                missingNames.Add(name);
                emptyItems[key] = new PermissionGrantCacheItem(isGranted: null);
            }
            else if (entry.Value?.IsGranted is not null)
            {
                staleNames.Add(name);
            }
        }

        if (staleNames.Count > 0)
        {
            await _SyncCacheAfterWriteAsync(staleNames, providerName, providerKey).ConfigureAwait(false);
        }

        if (missingNames.Count == 0)
        {
            return;
        }

        int filled;

        try
        {
            filled = await PermissionGrantCacheInvalidation
                .FillAbsentAsync(cache, emptyItems, _cacheExpiration, cancellationToken)
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Cache settlement faults are logged and never fail a durable delete.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            logger.LogFailedToInvalidateGrantCache(exception, missingNames.Count);
            await PermissionGrantCacheInvalidation
                .RemoveAsync(cache, missingNames, providerName, providerKey, logger)
                .ConfigureAwait(false);

            return;
        }

        if (filled < missingNames.Count)
        {
            // The shared tier holds an entry the read missed, or refused the write.
            await _SyncCacheAfterWriteAsync(missingNames, providerName, providerKey).ConfigureAwait(false);
        }
    }

    private static Dictionary<string, IReadOnlyList<string>> _GroupRemovedNames(List<PermissionGrantRecord> grants)
    {
        var grouped = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        if (grants.Count == 0)
        {
            return grouped;
        }

        foreach (var group in grants.GroupBy(static x => x.ProviderKey, StringComparer.Ordinal))
        {
            grouped[group.Key] = group.Select(static x => x.Name).Distinct(StringComparer.Ordinal).ToArray();
        }

        return grouped;
    }

    private static HashSet<string> _EnsureBatch(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey
    )
    {
        Argument.IsNotNullOrEmpty(names);
        Argument.IsNotNullOrEmpty(providerName);
        Argument.IsNotNullOrEmpty(providerKey);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(names);

        return names.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Writes <paramref name="isGranted" /> for every name in one repository transaction, then brings the cache to the
    /// stored statuses. A concurrent writer that changed one of these records between the read and the write fails the
    /// write; it is then planned again over the records that writer left, so the last writer wins.
    /// </summary>
    private async Task _SetAsync(
        HashSet<string> names,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken
    )
    {
        var tenantId = _WriteTenantId();

        for (var attempt = 1; ; attempt++)
        {
            var existing = await _repository
                .GetListAsync(names, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false);

            var readIds = existing.Select(x => x.Id).ToHashSet();
            var changes = _PlanChanges(names, existing, providerName, providerKey, isGranted, tenantId);

            try
            {
                // The replaced records and the new ones commit in one repository transaction: two commits could drop an
                // explicit grant or denial when the second one fails.
                if (changes.Replaced.Count > 0)
                {
                    await _repository
                        .SaveAsync([.. changes.Replacements, .. changes.Added], changes.Replaced, cancellationToken)
                        .ConfigureAwait(false);
                }
                else if (changes.Added.Count > 0)
                {
                    await _repository.InsertManyAsync(changes.Added, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (attempt < _MaxSaveAttempts && !cancellationToken.IsCancellationRequested)
            {
                // Only a collision with another writer is worth planning again; any other failure against unchanged records
                // is the caller's to see. A deadlock or serialization failure can be reported before the winner commits,
                // so unchanged records do not rule that collision out. A unique violation is reported after the winner
                // commits, so a real collision shows in the records.
                var mayPrecedeTheWinner =
                    RelationalFaults.IsConcurrencyConflict(exception) && !RelationalFaults.IsUniqueViolation(exception);

                if (
                    !mayPrecedeTheWinner
                    && !await _HasChangedAsync(exception, names, providerName, providerKey, readIds, cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    throw;
                }

                continue;
            }

            await _SyncCacheAfterWriteAsync(names, providerName, providerKey).ConfigureAwait(false);

            return;
        }
    }

    /// <summary>
    /// Reports whether another writer changed the records since <paramref name="readIds" /> were read. A failed read
    /// surfaces <paramref name="writeFailure" />, which is the failure the caller can act on, unless the
    /// caller cancelled.
    /// </summary>
    private async Task<bool> _HasChangedAsync(
        Exception writeFailure,
        HashSet<string> names,
        string providerName,
        string providerKey,
        HashSet<Guid> readIds,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var current = await _repository
                .GetListAsync(names, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false);

            return !current.Select(x => x.Id).ToHashSet().SetEquals(readIds);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            ExceptionDispatchInfo.Capture(writeFailure).Throw();
            throw;
        }
    }

    /// <summary>
    /// Writes <paramref name="isGranted" /> for every name inside the unit's transaction. A collision with a concurrent
    /// writer aborts that transaction, so it is the unit owner's to run again.
    /// </summary>
    private async Task _SetEnlistedAsync(
        IUnitOfWork unitOfWork,
        HashSet<string> names,
        string providerName,
        string providerKey,
        bool isGranted,
        string? newTenantId,
        CancellationToken cancellationToken
    )
    {
        var existing = await _repository
            .GetListEnlistedAsync(unitOfWork, names, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var changes = _PlanChanges(names, existing, providerName, providerKey, isGranted, newTenantId);

        if (changes.Replaced.Count > 0)
        {
            await _repository
                .DeleteManyEnlistedAsync(unitOfWork, changes.Replaced, cancellationToken)
                .ConfigureAwait(false);
            await _repository
                .InsertManyEnlistedAsync(unitOfWork, changes.Replacements, cancellationToken)
                .ConfigureAwait(false);
        }

        if (changes.Added.Count > 0)
        {
            await _repository
                .InsertManyEnlistedAsync(unitOfWork, changes.Added, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Plans the writes that bring every name to <paramref name="isGranted" />: a record holding the opposite state is
    /// replaced (grants are insert-only, so replacing is delete then insert), a name with no record gets one, and a name
    /// already in that state is left alone.
    /// </summary>
    /// <param name="newTenantId">
    /// The tenant stamped on new records. A grant also stamps it on a replaced denial; a revoke keeps the replaced
    /// grant's own tenant.
    /// </param>
    private GrantChanges _PlanChanges(
        HashSet<string> names,
        List<PermissionGrantRecord> existing,
        string providerName,
        string providerKey,
        bool isGranted,
        string? newTenantId
    )
    {
        // A name that already has a record may hold the opposite state, so the record count alone cannot decide
        // whether there is work to do — every name has to be classified.
        var replaced = existing.Where(x => x.IsGranted != isGranted).ToList();
        var replacements = replaced.ConvertAll(x => create(x.Name, isGranted ? newTenantId : x.TenantId));
        var added = names
            .Except(existing.Select(x => x.Name), StringComparer.Ordinal)
            .Select(name => create(name, newTenantId))
            .ToList();

        return new GrantChanges(replaced, replacements, added);

        PermissionGrantRecord create(string name, string? tenantId) =>
            new(guidGenerator.Create(), name, providerName, providerKey, isGranted, tenantId);
    }

    /// <param name="Replaced">The stored records of the opposite state, deleted before their replacements land.</param>
    /// <param name="Replacements">One record per replaced one, in the requested state.</param>
    /// <param name="Added">The records of names that had none.</param>
    private readonly record struct GrantChanges(
        List<PermissionGrantRecord> Replaced,
        List<PermissionGrantRecord> Replacements,
        List<PermissionGrantRecord> Added
    );

    /// <summary>
    /// Brings the cache entries of <paramref name="names" /> to the statuses the repository holds after this write,
    /// removing the entries when that fails. Storing what the repository holds, rather than the status this call wrote,
    /// keeps the last committed status cached when another writer's cache write lands after this one; storing a status
    /// rather than removing the entry keeps out a reader that loaded the rows before the write, because readers fill
    /// only an absent entry. The repository already holds the requested status, so a cache fault cannot reverse it and
    /// is logged, not thrown.
    /// </summary>
    private async Task _SyncCacheAfterWriteAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey
    )
    {
        await PermissionGrantCacheInvalidation
            .SyncOrRemoveAsync(cache, _repository, names, providerName, providerKey, _cacheExpiration, logger)
            .ConfigureAwait(false);
    }

    /// <summary>Runs the same sync, removing the entries when it fails, once the unit commits.</summary>
    private void _SyncCacheAfterCommit(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey
    )
    {
        PermissionGrantCacheInvalidation.SyncAfterCommit(
            unitOfWork,
            cache,
            _repository,
            currentTenant,
            names,
            providerName,
            providerKey,
            _cacheExpiration,
            logger
        );
    }

    /// <summary>
    /// Fills the entries a reader loaded from the repository, each only when absent. A writer stores its new status
    /// after its write lands, so an entry present here was written by a writer at least as new as this load; an
    /// unconditional write would let a load that read the rows before a concurrent revoke put the revoked grant back
    /// for the whole cache expiration.
    /// </summary>
    private async Task _FillCacheAsync(
        Dictionary<string, PermissionGrantCacheItem> cacheItems,
        CancellationToken cancellationToken
    )
    {
        if (cacheItems.Count == 0)
        {
            return;
        }

        await cache.TryInsertAllAsync(cacheItems, _cacheExpiration, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, PermissionGrantStatus>> _GetCachedItemsAsync(
        IReadOnlyList<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        var keyToName = new Dictionary<string, string>(names.Count, StringComparer.Ordinal);
        var cacheKeys = new List<string>(names.Count);

        foreach (var name in names)
        {
            var key = PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey);
            cacheKeys.Add(key);
            keyToName[key] = name;
        }

        var cacheItemsMap = await cache.GetAllAsync(cacheKeys, cancellationToken).ConfigureAwait(false);

        var notCachedNames = cacheItemsMap
            .Where(x => !x.Value.HasValue)
            .Select(x => keyToName.TryGetValue(x.Key, out var n) ? n : _GetPermissionNameFormCacheKey(x.Key))
            .ToArray();

        logger.LogGetCachedItems(cacheKeys);

        if (notCachedNames.Length == 0)
        {
            logger.LogFoundInCache(cacheKeys);

            return cacheItemsMap.ToDictionary(
                x => keyToName.TryGetValue(x.Key, out var n) ? n : _GetPermissionNameFormCacheKey(x.Key),
                x => PermissionGrantStatus.From(x.Value.Value?.IsGranted),
                StringComparer.Ordinal
            );
        }

        // Some cache items aren't found in the cache, get them from the database
        logger.LogNotFoundInCache(notCachedNames);

        var newCacheItems = await _CacheSomeAsync(notCachedNames, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);
        var result = new Dictionary<string, PermissionGrantStatus>(StringComparer.Ordinal);

        foreach (var cacheKey in cacheKeys)
        {
            var cachedItem = cacheItemsMap.GetOrDefault(cacheKey);
            var item = newCacheItems.GetOrDefault(cacheKey) ?? (cachedItem.HasValue ? cachedItem.Value : null);
            var permissionName = keyToName.TryGetValue(cacheKey, out var n)
                ? n
                : _GetPermissionNameFormCacheKey(cacheKey);

            result[permissionName] = PermissionGrantStatus.From(item?.IsGranted);
        }

        return result;
    }

    private async Task<Dictionary<string, PermissionGrantCacheItem>> _CacheSomeAsync(
        string[] names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        using var loadLock = await _LoadLock
            .LockAsync($"{providerName}\n{providerKey}", cancellationToken)
            .ConfigureAwait(false);

        var cacheKeys = new string[names.Length];

        for (var i = 0; i < names.Length; i++)
        {
            cacheKeys[i] = PermissionGrantCacheItem.CalculateCacheKey(names[i], providerName, providerKey);
        }

        var recheckedMap = await cache.GetAllAsync(cacheKeys, cancellationToken).ConfigureAwait(false);
        var cacheItems = new Dictionary<string, PermissionGrantCacheItem>(names.Length, StringComparer.Ordinal);
        var stillMissedNames = new List<string>();

        for (var i = 0; i < names.Length; i++)
        {
            var cacheKey = cacheKeys[i];

            if (recheckedMap.TryGetValue(cacheKey, out var cached) && cached.HasValue)
            {
                cacheItems[cacheKey] = cached.Value ?? new PermissionGrantCacheItem(isGranted: null);

                continue;
            }

            stillMissedNames.Add(names[i]);
        }

        if (stillMissedNames.Count == 0)
        {
            return cacheItems;
        }

        var missedArray = stillMissedNames.ToArray();

        logger.LogGettingNotCachedGrantedPermissions(providerName, providerKey);

        var definitions = await _GetDbPermissionsDefinitionsAsync(missedArray, cancellationToken).ConfigureAwait(false);
        var dbPermissionGrants = await _repository
            .GetListAsync(missedArray, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var grantsLookup = dbPermissionGrants.ToDictionary(g => g.Name, g => g.IsGranted, StringComparer.Ordinal);

        logger.LogSettingCacheItems(definitions.Length);

        var itemsToFill = new Dictionary<string, PermissionGrantCacheItem>(definitions.Length, StringComparer.Ordinal);

        foreach (var permission in definitions)
        {
            var cacheKey = PermissionGrantCacheItem.CalculateCacheKey(permission.Name, providerName, providerKey);

            // If there's a record in DB, use its IsGranted value (true or false)
            // If no record, it's undefined (null)
            bool? isGranted = grantsLookup.TryGetValue(permission.Name, out var granted) ? granted : null;
            var item = new PermissionGrantCacheItem(isGranted);
            itemsToFill[cacheKey] = item;
            cacheItems[cacheKey] = item;
        }

        await _FillCacheAsync(itemsToFill, cancellationToken).ConfigureAwait(false);
        logger.LogFinishedSettingCacheItems(definitions.Length);

        return cacheItems;
    }

    private async Task<PermissionGrantStatus> _CacheAllAndGetAsync(
        string providerName,
        string providerKey,
        string permissionToFind,
        CancellationToken cancellationToken
    )
    {
        using var loadLock = await _LoadLock
            .LockAsync($"{providerName}\n{providerKey}", cancellationToken)
            .ConfigureAwait(false);

        var cached = await cache
            .GetAsync(
                PermissionGrantCacheItem.CalculateCacheKey(permissionToFind, providerName, providerKey),
                cancellationToken
            )
            .ConfigureAwait(false);

        if (cached.HasValue)
        {
            return PermissionGrantStatus.From(cached.Value?.IsGranted);
        }

        var statuses = await _CacheAllAsync(providerName, providerKey, cancellationToken).ConfigureAwait(false);

        return statuses.TryGetValue(permissionToFind, out var isGranted)
            ? PermissionGrantStatus.From(isGranted)
            : PermissionGrantStatus.Undefined;
    }

    public async Task RefreshAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKey);
        _EnsureKey(providerName, providerKey);

        var definitions = await permissionDefinitionManager
            .GetPermissionsAsync(cancellationToken)
            .ConfigureAwait(false);

        // Swapped in like a write's cache update, not overwritten: a refresh that loaded the rows before a concurrent
        // write would otherwise put the old status back over the write's. A failed refresh drops the entries before it
        // throws, so the caller that asked for fresh statuses is not left reading the stale ones.
        await PermissionGrantCacheInvalidation
            .SyncOrRemoveThenThrowAsync(
                cache,
                _repository,
                definitions.Select(x => x.Name).ToList(),
                providerName,
                providerKey,
                _cacheExpiration,
                logger,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Loads every grant for the provider target, writes one cache entry per known definition (a missing row caches
    /// as undefined), and returns the per-name grant value so callers can answer a lookup from the same load.
    /// </summary>
    private async Task<Dictionary<string, bool?>> _CacheAllAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        var definitions = await permissionDefinitionManager
            .GetPermissionsAsync(cancellationToken)
            .ConfigureAwait(false);

        logger.LogGettingAllGrantedPermissions(providerName, providerKey);

        var allPermissionGrants = await _repository
            .GetListAsync(providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);
        var grantsLookup = allPermissionGrants.ToDictionary(g => g.Name, g => g.IsGranted, StringComparer.Ordinal);

        logger.LogSettingCacheItemsForDefinitions(definitions.Count);

        Dictionary<string, PermissionGrantCacheItem> cacheItems = [with(StringComparer.Ordinal)];
        Dictionary<string, bool?> statuses = [with(StringComparer.Ordinal)];

        foreach (var permission in definitions)
        {
            var cacheKey = PermissionGrantCacheItem.CalculateCacheKey(permission.Name, providerName, providerKey);

            // A row decides granted or prohibited; no row is undefined, and the cache stores that distinction.
            bool? isGranted = grantsLookup.TryGetValue(permission.Name, out var granted) ? granted : null;
            cacheItems[cacheKey] = new PermissionGrantCacheItem(isGranted);
            statuses[permission.Name] = isGranted;
        }

        await _FillCacheAsync(cacheItems, cancellationToken).ConfigureAwait(false);

        logger.LogFinishedSettingCacheItemsForDefinitions(definitions.Count);

        return statuses;
    }

    private async Task<PermissionDefinition[]> _GetDbPermissionsDefinitionsAsync(
        string[] names,
        CancellationToken cancellationToken = default
    )
    {
        if (names.Length == 0)
        {
            return [];
        }

        var definitions = await permissionDefinitionManager
            .GetPermissionsAsync(cancellationToken)
            .ConfigureAwait(false);

        // HashSet lookup instead of a names.Exists scan per definition (O(D x N) -> O(D + N)).
        var nameSet = names.ToHashSet(StringComparer.Ordinal);

        return [.. definitions.Where(definition => nameSet.Contains(definition.Name))];
    }

    private static string _GetPermissionNameFormCacheKey(string key)
    {
        var permissionName = PermissionGrantCacheItem.GetPermissionNameFormCacheKeyOrDefault(key);
        Ensure.True(permissionName is not null, $"Invalid permission cache key `{key}` permission name not found");

        return permissionName;
    }

    #endregion Helpers
}

/// <summary>
/// Caching read/write layer over the permission grant repository. Reads are served from a
/// tenant-scoped cache (<see cref="PermissionManagementOptions.GrantCacheExpiration"/>, 5 hours by default) and
/// populated on first miss by loading all grants for the provider in a single repository call. A miss fills only
/// entries that are still absent, and every write stores the status it wrote (a delete stores undefined) instead of
/// removing the entry, so a load that read the rows before a concurrent write cannot put the old status back.
/// <para>
/// An explicit <c>Revoke</c> writes a denial record (<c>IsGranted = false</c>) — it does NOT delete
/// the row — so the cache can distinguish <c>Prohibited</c> from <c>Undefined</c>.
/// </para>
/// <para>
/// Every member throws <see cref="ArgumentException"/> before touching storage when a permission name, provider name,
/// provider key, or tenant id is text some provider would not keep unchanged: surrounding white space (SQL Server ignores trailing spaces when
/// it compares keys, so <c>"acme"</c> and <c>"acme "</c> would address one row there and two on PostgreSQL), a NUL
/// character (PostgreSQL cannot store it), or an unpaired UTF-16 surrogate (SqlClient rewrites it to U+FFFD, merging
/// distinct keys). See <c>Argument.IsPortableKey</c>.
/// </para>
/// <para>
/// Every implementation supplies <see cref="SetVersionedEnlistedAsync" />. The other enlisted members
/// (<c>*EnlistedAsync</c>) default to throwing <see cref="NotSupportedException" />.
/// </para>
/// </summary>
public interface IPermissionGrantStore
{
    /// <summary>
    /// Returns the grant status of a single permission for the given provider target. A cache miss triggers
    /// a full load of all grants for that provider target so subsequent lookups are served from cache.
    /// </summary>
    Task<PermissionGrantStatus> IsGrantedAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the grant status for each of the requested permission names for the given provider target.
    /// </summary>
    /// <param name="names">Must not be empty.</param>
    Task<Dictionary<string, PermissionGrantStatus>> IsGrantedAsync(
        IReadOnlyList<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the grant status for each (permission name, provider key) pair the request covers, in one
    /// batched read per provider key, so a caller checking several targets of one provider (for example
    /// every role a user holds) pays one call instead of one per target.
    /// </summary>
    /// <remarks>
    /// The result is keyed by provider key, then by permission name. Every requested name appears for every
    /// requested key: a name with no record anywhere resolves to <see cref="PermissionGrantStatus.Undefined"/>.
    /// Must agree with <see cref="IsGrantedAsync(string, string, string, CancellationToken)"/>: a (name, key)
    /// pair resolvable through the single-target read resolves identically here, and vice versa.
    /// </remarks>
    /// <param name="names">The permission names to resolve. Must not be empty.</param>
    /// <param name="providerName">The provider name the keys belong to.</param>
    /// <param name="providerKeys">The provider targets to resolve the names for. Must not be empty.</param>
    Task<Dictionary<string, Dictionary<string, PermissionGrantStatus>>> IsGrantedAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns all grant records (granted and denied) for the given provider target.</summary>
    Task<List<PermissionGrant>> GetAllGrantsAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Grants a permission for the provider target in the current tenant. If a denial record already exists it is
    /// replaced with a grant; if the record is already granted the call is a no-op. Updates the cache on success.
    /// </summary>
    /// <remarks>
    /// Like <see cref="RevokeAsync(string, string, string, CancellationToken)"/>, the lookup, the written record, and
    /// the cache entry all use <see cref="ICurrentTenant.Id"/>. To grant for another tenant, switch the current tenant
    /// first with <c>currentTenant.Change(tenantId)</c>.
    /// </remarks>
    Task GrantAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Batch overload of <see cref="GrantAsync(string, string, string, CancellationToken)"/>, in the current tenant.
    /// Skips names that already have an active grant record. Converts denial records to grants.
    /// </summary>
    /// <param name="names">Must not be empty.</param>
    Task GrantAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Writes an explicit denial (Prohibited) for the provider target. If a grant record already exists it
    /// is replaced with a denial; if the record is already denied the call is a no-op. Updates the cache.
    /// </summary>
    Task RevokeAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Batch overload of <see cref="RevokeAsync(string, string, string, CancellationToken)"/>.
    /// Converts grant records to denials and inserts denial records for names with no existing record.
    /// </summary>
    /// <param name="names">Must not be empty.</param>
    Task RevokeAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reloads every grant for the provider target from the repository and replaces the cached statuses, so a
    /// long-lived consumer can observe a change made outside <see cref="IPermissionManager"/> and the repository
    /// before <see cref="PermissionManagementOptions.GrantCacheExpiration"/> elapses.
    /// </summary>
    Task RefreshAsync(string providerName, string providerKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the grant or denial records matching <paramref name="names" /> for the provider target and marks their
    /// cache entries undefined, leaving other grants untouched.
    /// </summary>
    /// <returns>The names whose records were deleted; empty when none existed.</returns>
    Task<IReadOnlyList<string>> UnsetAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not implement selective permission unset.");
    }

    /// <summary>
    /// Deletes every grant and denial of the provider target and marks their cache entries undefined.
    /// </summary>
    /// <returns>The names whose records were deleted; empty when the target had none.</returns>
    /// <exception cref="NotSupportedException">This store does not implement the member.</exception>
    Task<IReadOnlyList<string>> DeleteAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not implement deleting a provider target's grants.");
    }

    /// <summary>
    /// Deletes every grant and denial for all specified <paramref name="providerKeys"/> of
    /// <paramref name="providerName"/> in the current tenant and marks their cache entries undefined.
    /// </summary>
    /// <returns>The deleted permission names grouped by affected provider key; empty when none existed.</returns>
    /// <exception cref="NotSupportedException">This store does not implement bulk deletion.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException(
            $"{GetType().Name} does not implement deleting multiple provider targets' grants."
        );
    }

    /// <summary>
    /// Deletes every grant and denial whose provider key starts with <paramref name="providerKeyPrefix"/> for
    /// <paramref name="providerName"/> in the current tenant and marks their cache entries undefined.
    /// </summary>
    /// <returns>The deleted permission names grouped by affected provider key; empty when none matched.</returns>
    /// <exception cref="NotSupportedException">This store does not implement prefix deletion.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException($"{GetType().Name} does not implement deleting grants by provider key prefix.");
    }

    /// <summary>
    /// Reads the records of <paramref name="names"/> for the target in the current tenant straight from the
    /// repository, with the group's version.
    /// </summary>
    /// <param name="names">Must not be empty.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>One entry per distinct name, and the version <see cref="PermissionGrantVersion.Compute"/> gives the records.</returns>
    /// <exception cref="NotSupportedException">This store cannot read a versioned group.</exception>
    Task<VersionedPermissionGrants> GetVersionedAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotVersioned();
    }

    /// <summary>
    /// Brings every named permission to the given state (<see langword="true"/> grant, <see langword="false"/>
    /// prohibit, <see langword="null"/> remove the record), but only while the group still has
    /// <paramref name="expectedVersion"/>. A failure that leaves the version unchanged, such as a spurious
    /// serialization failure, is tried again, up to three attempts.
    /// </summary>
    /// <param name="grants">The states keyed by permission name; the same names the version was read for.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="expectedVersion">The version <see cref="GetVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="System.Data.DBConcurrencyException">The group changed after the version was read.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot write a versioned group.</exception>
    Task<string> SetVersionedAsync(
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotVersioned();
    }

    /// <summary>
    /// Writes the same changes as <see cref="SetVersionedAsync"/> inside <paramref name="unitOfWork" />'s transaction, in
    /// one attempt, and keeps other writers off the group until the unit ends.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="grants">The states keyed by permission name; the same names the version was read for.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="expectedVersion">The version <see cref="GetVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The group's version after the write, computed inside the unit's transaction.</returns>
    /// <exception cref="System.Data.DBConcurrencyException">
    /// The group changed after <paramref name="expectedVersion"/> was read, or the write lost to a concurrent one. The
    /// unit can only be rolled back.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot write a versioned group inside a unit of work.</exception>
    Task<string> SetVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Batch grant inside <paramref name="unitOfWork" />'s transaction: the same writes as
    /// <see cref="GrantAsync(IReadOnlyCollection{string}, string, string, CancellationToken)"/>, with the cache
    /// updated after the unit commits instead of at write time.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="names">Must not be empty.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task GrantEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Batch revoke inside <paramref name="unitOfWork" />'s transaction: the same writes as
    /// <see cref="RevokeAsync(IReadOnlyCollection{string}, string, string, CancellationToken)"/>, with the cache updated
    /// after the unit commits instead of at write time.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="names">Must not be empty.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task RevokeEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Deletes the grant or denial records matching <paramref name="names" /> for the provider target inside
    /// <paramref name="unitOfWork" />'s transaction, and marks their cache entries undefined after the unit commits.
    /// </summary>
    /// <returns>The names whose records were deleted; empty when none existed.</returns>
    Task<IReadOnlyList<string>> UnsetEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Deletes every grant and denial of the provider target inside <paramref name="unitOfWork" />'s transaction, and
    /// marks their cache entries undefined after the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The names whose records were deleted; empty when the target had none.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task<IReadOnlyList<string>> DeleteEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Deletes every grant and denial for all specified <paramref name="providerKeys"/> inside
    /// <paramref name="unitOfWork" />'s transaction, and marks their cache entries undefined after the unit commits.
    /// </summary>
    /// <returns>The deleted permission names grouped by affected provider key; empty when none existed.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Deletes every grant and denial whose provider key starts with <paramref name="providerKeyPrefix"/> inside
    /// <paramref name="unitOfWork" />'s transaction, and marks their cache entries undefined after the unit commits.
    /// </summary>
    /// <returns>The deleted permission names grouped by affected provider key; empty when none matched.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    private static NotSupportedException _NotEnlistable()
    {
        return new NotSupportedException("The configured permission grant store cannot run inside a unit of work.");
    }

    private static NotSupportedException _NotVersioned()
    {
        return new NotSupportedException(
            "The configured permission grant store cannot read or write a versioned group."
        );
    }
}

internal static partial class PermissionGrantStoreLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "GetCacheItem",
        Level = LogLevel.Debug,
        Message = "PermissionStore.GetCacheItemAsync: {CacheKey}"
    )]
    internal static partial void LogGetCacheItem(this ILogger logger, string cacheKey);

    [LoggerMessage(
        EventId = 2,
        EventName = "PermissionFoundInCache",
        Level = LogLevel.Debug,
        Message = "Permission found in the cache: {CacheKey}"
    )]
    internal static partial void LogPermissionFoundInCache(this ILogger logger, string cacheKey);

    [LoggerMessage(
        EventId = 3,
        EventName = "PermissionNotFoundInCache",
        Level = LogLevel.Debug,
        Message = "Permission not found in the cache: {CacheKey}"
    )]
    internal static partial void LogPermissionNotFoundInCache(this ILogger logger, string cacheKey);

    [LoggerMessage(
        EventId = 4,
        EventName = "GetCachedItems",
        Level = LogLevel.Debug,
        Message = "PermissionStore._GetCachedItemsAsync: {CacheKeys}"
    )]
    internal static partial void LogGetCachedItems(this ILogger logger, IReadOnlyList<string> cacheKeys);

    [LoggerMessage(
        EventId = 5,
        EventName = "FoundInCache",
        Level = LogLevel.Debug,
        Message = "Found in the cache: {CacheKeys}"
    )]
    internal static partial void LogFoundInCache(this ILogger logger, IReadOnlyList<string> cacheKeys);

    [LoggerMessage(
        EventId = 6,
        EventName = "NotFoundInCache",
        Level = LogLevel.Debug,
        Message = "Not found in the cache: {Names}"
    )]
    internal static partial void LogNotFoundInCache(this ILogger logger, string[] names);

    [LoggerMessage(
        EventId = 7,
        EventName = "GettingNotCachedGrantedPermissions",
        Level = LogLevel.Debug,
        Message = "Getting not cache granted permissions from the repository for this provider name,key: {ProviderName},{ProviderKey}"
    )]
    internal static partial void LogGettingNotCachedGrantedPermissions(
        this ILogger logger,
        string providerName,
        string providerKey
    );

    [LoggerMessage(
        EventId = 8,
        EventName = "SettingCacheItems",
        Level = LogLevel.Debug,
        Message = "Setting the cache items. Count: {PermissionsCount}"
    )]
    internal static partial void LogSettingCacheItems(this ILogger logger, int permissionsCount);

    [LoggerMessage(
        EventId = 9,
        EventName = "FinishedSettingCacheItems",
        Level = LogLevel.Debug,
        Message = "Finished setting the cache items. Count: {PermissionsCount}"
    )]
    internal static partial void LogFinishedSettingCacheItems(this ILogger logger, int permissionsCount);

    [LoggerMessage(
        EventId = 10,
        EventName = "GettingAllGrantedPermissions",
        Level = LogLevel.Debug,
        Message = "Getting all granted permissions from the repository for this provider name,key: {ProviderName},{ProviderKey}"
    )]
    internal static partial void LogGettingAllGrantedPermissions(
        this ILogger logger,
        string providerName,
        string providerKey
    );

    [LoggerMessage(
        EventId = 11,
        EventName = "SettingCacheItemsForDefinitions",
        Level = LogLevel.Debug,
        Message = "Permissions - Set the cache items. Count: {DefinitionsCount}"
    )]
    internal static partial void LogSettingCacheItemsForDefinitions(this ILogger logger, int definitionsCount);

    [LoggerMessage(
        EventId = 12,
        EventName = "FinishedSettingCacheItemsForDefinitions",
        Level = LogLevel.Debug,
        Message = "Finished setting the cache items. Count: {DefinitionsCount}"
    )]
    internal static partial void LogFinishedSettingCacheItemsForDefinitions(this ILogger logger, int definitionsCount);
}
