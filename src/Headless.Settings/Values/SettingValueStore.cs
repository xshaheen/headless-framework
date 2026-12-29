// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.ExceptionServices;
using Headless.Caching;
using Headless.Checks;
using Headless.Threading;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Settings;

/// <summary>Default <see cref="ISettingValueStore"/> implementation that reads from and writes to the repository, with read-through caching via <see cref="ICache{T}"/>.</summary>
internal sealed class SettingValueStore(
    ISettingValueRecordRepository valueRepository,
    ISettingDefinitionManager definitionManager,
    IGuidGenerator guidGenerator,
    ICache<SettingValueCacheItem> cache,
    IOptions<SettingManagementOptions> options,
    ILogger<SettingValueStore> logger
) : ISettingValueStore
{
    private readonly ISettingValueRecordRepository _repository = (
        valueRepository as ISettingValueRepositoryForStore
    )?.ForStore(cache) ?? valueRepository;

    private readonly TimeSpan _cacheExpiration = options.Value.ValueCacheExpiration;

    // Concurrent misses for one provider key share one load: the first caller reads the repository and fills the
    // cache, and the others re-read the cache it filled. A waiter only ever uses what the cache holds for its own key,
    // so the lock decides ordering, never results. Static, so the store needs no disposal; distinct stores and keys
    // merely share the striped lock table.
    private static readonly KeyedAsyncLock _LoadLock = new();

    /// <summary>How many times a batch is planned and saved before a concurrent-writer collision is surfaced.</summary>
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

    private static void _EnsureVersion(string currentVersion, string expectedVersion)
    {
        if (!string.Equals(currentVersion, expectedVersion, StringComparison.Ordinal))
        {
            throw new DBConcurrencyException("The setting values changed after the version was read.");
        }
    }

    /// <inheritdoc/>
    public async Task<string?> GetOrDefaultAsync(
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey, name);

        var cacheKey = SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey);
        var existValueCacheItem = await cache.GetAsync(cacheKey, cancellationToken).ConfigureAwait(false);

        if (existValueCacheItem.HasValue)
        {
            return existValueCacheItem.Value?.Value;
        }

        var valueCacheItem = await _CacheAllAndGetAsync(
                providerName,
                providerKey,
                nameToFind: name,
                cancellationToken: cancellationToken
            )
            .ConfigureAwait(false);

        return valueCacheItem;
    }

    /// <inheritdoc/>
    public async Task<List<SettingValue>> GetAllProviderValuesAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey);

        var settings = await _repository
            .GetListAsync(providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        return settings.ConvertAll(x => new SettingValue(x.Name, x.Value));
    }

    /// <inheritdoc/>
    public async Task<List<SettingValue>> GetAllAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(names);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(names);

        if (names.Count == 1)
        {
            var name = names.First();
            var value = await GetOrDefaultAsync(name, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false);

            return [new SettingValue(name, value)];
        }

        var cacheItems = await _GetCachedItemsAsync(names, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        return cacheItems;
    }

    /// <inheritdoc/>
    public Task SetAsync(
        string name,
        string value,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(name);
        Argument.IsNotNull(value);

        return SetAllAsync(
            new Dictionary<string, string?>(1, StringComparer.Ordinal) { [name] = value },
            providerName,
            providerKey,
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public async Task SetAllAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(values);
        Argument.IsNotNull(providerName);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(values.Keys);

        if (values.Count == 0)
        {
            return;
        }

        var names = values.Keys.ToHashSet(StringComparer.Ordinal);

        for (var attempt = 1; ; attempt++)
        {
            var existingRecords = await _repository
                .GetListAsync(names, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false);

            var readIds = existingRecords.Select(x => x.Id).ToHashSet();
            var changes = _PlanChanges(values, existingRecords, providerName, providerKey);

            try
            {
                await _repository
                    .SaveAsync(changes.Inserted, changes.Updated, changes.Deleted, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (attempt < _MaxSaveAttempts && !cancellationToken.IsCancellationRequested)
            {
                // Only a collision with another writer is worth planning again; any other failure against unchanged rows
                // is the caller's to see. A deadlock or serialization failure can be reported before the winner commits,
                // so unchanged rows do not rule that collision out. A unique violation is reported after the winner
                // commits, so a real collision shows in the rows.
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

            await SettingValueCacheInvalidation
                .SyncOrRemoveThenThrowAsync(
                    cache,
                    _repository,
                    names,
                    providerName,
                    providerKey,
                    _cacheExpiration,
                    logger
                )
                .ConfigureAwait(false);

            return;
        }
    }

    /// <summary>
    /// Reports whether another writer inserted or deleted rows since <paramref name="readIds" /> were read. A failed read
    /// surfaces <paramref name="writeFailure" />, which is the failure the caller can act on, unless the
    /// caller cancelled.
    /// </summary>
    private async Task<bool> _HasChangedAsync(
        Exception writeFailure,
        HashSet<string> names,
        string providerName,
        string? providerKey,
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

    /// <summary>Splits the requested values into the inserts, updates, and deletes that bring the stored rows to them.</summary>
    private BatchChanges _PlanChanges(
        IReadOnlyDictionary<string, string?> values,
        List<SettingValueRecord> existingRecords,
        string providerName,
        string? providerKey
    )
    {
        var existingByName = existingRecords.ToDictionary(x => x.Name, StringComparer.Ordinal);
        var changes = new BatchChanges();

        foreach (var (name, value) in values)
        {
            existingByName.TryGetValue(name, out var existing);

            if (value is null)
            {
                if (existing is not null)
                {
                    changes.Deleted.Add(existing);
                }

                continue;
            }

            if (existing is null)
            {
                changes.Inserted.Add(
                    new SettingValueRecord(guidGenerator.Create(), name, value, providerName, providerKey)
                );
            }
            else if (!string.Equals(existing.Value, value, StringComparison.Ordinal))
            {
                existing.Value = value;
                changes.Updated.Add(existing);
            }
        }

        return changes;
    }

    private sealed class BatchChanges
    {
        public List<SettingValueRecord> Inserted { get; } = [];

        public List<SettingValueRecord> Updated { get; } = [];

        public List<SettingValueRecord> Deleted { get; } = [];
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey, name);

        var settings = await _repository
            .FindAllAsync(name, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        // No row still runs the cache update below: an earlier delete may have committed without reaching the cache, and
        // the update throws unless it reaches the shared tier, where a read would report a fault as a miss.
        if (settings.Count > 0)
        {
            await _repository.DeleteAsync(settings, cancellationToken).ConfigureAwait(false);
        }

        // A delete using a null provider key can remove rows from multiple cache scopes.
        var requestedScope = (ProviderName: providerName, ProviderKey: providerKey);
        var scopes = settings
            .Select(record => (record.ProviderName, record.ProviderKey))
            .Where(scope => scope != requestedScope)
            .Distinct()
            .Append(requestedScope);

        foreach (var scope in scopes)
        {
            if (scope == requestedScope)
            {
                await SettingValueCacheInvalidation
                    .SyncOrRemoveThenThrowAsync(
                        cache,
                        _repository,
                        [name],
                        scope.ProviderName,
                        scope.ProviderKey,
                        _cacheExpiration,
                        logger
                    )
                    .ConfigureAwait(false);

                continue;
            }

            // A fault in one additional scope must leave the other scopes a chance to refresh, so it is logged, not
            // thrown, and its entry goes rather than serve the deleted value.
            await SettingValueCacheInvalidation
                .SyncOrRemoveAsync(
                    cache,
                    _repository,
                    [name],
                    scope.ProviderName,
                    scope.ProviderKey,
                    _cacheExpiration,
                    logger
                )
                .ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> DeleteAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _EnsureKey(providerName, providerKey);

        var records = await _repository
            .GetListAsync(providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var changedNames = records.ConvertAll(x => x.Name);

        if (records.Count > 0)
        {
            await _repository.DeleteAsync(records, cancellationToken).ConfigureAwait(false);

            // The delete is durable, so a caller that stops waiting must not leave its values cached.
            cancellationToken = CancellationToken.None;
        }

        try
        {
            if (records.Count > 0)
            {
                await SettingValueCacheInvalidation
                    .SyncOrRemoveThenThrowAsync(
                        cache,
                        _repository,
                        changedNames,
                        providerName,
                        providerKey,
                        _cacheExpiration,
                        logger
                    )
                    .ConfigureAwait(false);
            }

            await _ClearEntriesWithoutRowAsync(
                    changedNames,
                    providerName,
                    providerKey,
                    definitions: null,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch
        {
            CommittedSettingDeletes.Report(changedNames);

            throw;
        }

        return changedNames;
    }

    /// <inheritdoc/>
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

        var records = await _repository
            .GetListAsync(providerName, distinctKeys, cancellationToken)
            .ConfigureAwait(false);

        return await _DeleteGroupedAsync(records, providerName, distinctKeys, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        SettingValueScopeValidation.ValidatePrefixScope(providerName, providerKeyPrefix);
        SettingValueScopeValidation.EnsurePrefixDeleteAllowed(providerName);

        var records = await _repository
            .GetListByProviderKeyPrefixAsync(providerName, providerKeyPrefix, cancellationToken)
            .ConfigureAwait(false);

        return await _DeleteGroupedAsync(records, providerName, settleKeys: null, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Finishes an earlier scope delete that committed but could not reach the cache: empties the entry of every defined
    /// name outside <paramref name="changedNames"/> that still holds a value, and adds the name to that list. Without
    /// this, a retry would succeed and leave the deleted value cached until it expires.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A hybrid cache reports an unreachable shared tier as misses, so a missing entry proves nothing. Writing an empty
    /// entry where none exists does: it throws on a fault, or falls short of the count when the tier refused it or holds
    /// an entry the read missed. For a scope that holds nothing, that is one bulk read and at most one bulk write,
    /// however many names are defined.
    /// </para>
    /// <para>
    /// An entry the local tier holds as empty is trusted. A failed write drops the local entries it covers, so the
    /// instance that failed never trusts one. Proving every empty entry against the shared tier would cost one
    /// compare-and-swap and one peer invalidation per defined name on each delete.
    /// </para>
    /// </remarks>
    private async Task _ClearEntriesWithoutRowAsync(
        List<string> changedNames,
        string providerName,
        string? providerKey,
        IReadOnlyList<SettingDefinition>? definitions,
        CancellationToken cancellationToken
    )
    {
        definitions ??= await definitionManager.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var keys = definitions
            .Select(definition => definition.Name)
            .Except(changedNames, StringComparer.Ordinal)
            .ToDictionary(
                name => SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey),
                StringComparer.Ordinal
            );

        if (keys.Count == 0)
        {
            return;
        }

        var entries = await cache.GetAllAsync(keys.Keys, cancellationToken).ConfigureAwait(false);
        var staleNames = new List<string>();
        var missingNames = new List<string>();
        var emptyItems = new Dictionary<string, SettingValueCacheItem>(StringComparer.Ordinal);

        foreach (var (key, name) in keys)
        {
            if (!entries.TryGetValue(key, out var entry) || !entry.HasValue)
            {
                missingNames.Add(name);
                emptyItems[key] = new SettingValueCacheItem(value: null);
            }
            else if (entry.Value?.Value is not null)
            {
                staleNames.Add(name);
            }
        }

        if (staleNames.Count > 0)
        {
            // Before the update, which removes the entries when it fails: a later retry could no longer tell that they
            // held a value.
            changedNames.AddRange(staleNames);

            await SettingValueCacheInvalidation
                .SyncOrRemoveThenThrowAsync(
                    cache,
                    _repository,
                    staleNames,
                    providerName,
                    providerKey,
                    _cacheExpiration,
                    logger
                )
                .ConfigureAwait(false);
        }

        var filled = await SettingValueCacheInvalidation
            .FillAbsentAsync(cache, emptyItems, _cacheExpiration, cancellationToken)
            .ConfigureAwait(false);

        if (filled < missingNames.Count)
        {
            // The shared tier holds an entry the read missed, or refused the write. The update empties what is there,
            // and throws when it cannot reach the tier.
            await SettingValueCacheInvalidation
                .SyncOrRemoveThenThrowAsync(
                    cache,
                    _repository,
                    missingNames,
                    providerName,
                    providerKey,
                    _cacheExpiration,
                    logger
                )
                .ConfigureAwait(false);

            changedNames.AddRange(missingNames);
        }
    }

    /// <inheritdoc/>
    public async Task<VersionedSettingValues> GetAllVersionedAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(names);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(names);

        // Not through the cache: the values and the version must come from one read, or a stale cached value could be
        // edited and saved under a current version.
        var records = await _repository
            .GetListAsync(names, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var valueByName = new Dictionary<string, string>(records.Count, StringComparer.Ordinal);

        foreach (var record in records)
        {
            valueByName.TryAdd(record.Name, record.Value);
        }

        var values = names.Select(name => new SettingValue(name, valueByName.GetValueOrDefault(name))).ToList();

        return new VersionedSettingValues(
            values,
            SettingValueVersion.Compute(providerName, providerKey, names, records)
        );
    }

    /// <inheritdoc/>
    public async Task<string> SetAllVersionedAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(values);
        Argument.IsNotNull(providerName);
        Argument.IsNotNull(expectedVersion);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(values.Keys);

        var names = values.Keys.ToHashSet(StringComparer.Ordinal);

        var existingRecords = await _repository
            .GetListAsync(names, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        // Checked here too, so a stale write fails before it opens a transaction.
        _EnsureVersion(SettingValueVersion.Compute(providerName, providerKey, names, existingRecords), expectedVersion);

        var changes = _PlanChanges(values, existingRecords, providerName, providerKey);

        var committedVersion = await _repository
            .SaveIfVersionAsync(
                names,
                providerName,
                providerKey,
                expectedVersion,
                changes.Inserted,
                changes.Updated,
                changes.Deleted,
                cancellationToken
            )
            .ConfigureAwait(false);

        // The write committed, so cache maintenance must not report a rejected save.
        await SettingValueCacheInvalidation
            .SyncOrRemoveAsync(cache, _repository, names, providerName, providerKey, _cacheExpiration, logger)
            .ConfigureAwait(false);

        return committedVersion;
    }

    /// <inheritdoc/>
    public async Task<string?> GetOrDefaultEnlistedAsync(
        IUnitOfWork unitOfWork,
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        _EnsureKey(providerName, providerKey, name);

        // Not through the cache: the unit may already have written this value, and the cache only learns of it after
        // the commit.
        var records = await _repository
            .GetListEnlistedAsync(unitOfWork, [name], providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        return records is [var record, ..] ? record.Value : null;
    }

    /// <inheritdoc/>
    public async Task<List<SettingValue>> GetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrEmpty(names);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(names);

        // Not through the cache: the unit may already have written these values, and the cache only learns of them
        // after the commit.
        var records = await _repository
            .GetListEnlistedAsync(unitOfWork, names, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var valueByName = new Dictionary<string, string>(records.Count, StringComparer.Ordinal);

        foreach (var record in records)
        {
            valueByName.TryAdd(record.Name, record.Value);
        }

        return [.. names.Select(name => new SettingValue(name, valueByName.GetValueOrDefault(name)))];
    }

    /// <inheritdoc/>
    public async Task SetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(values);
        Argument.IsNotNull(providerName);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(values.Keys);

        if (values.Count == 0)
        {
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted setting write");

            return;
        }

        // One attempt, unlike SetAllAsync: a failed statement aborts the unit's transaction, so only the unit's owner
        // can decide whether to run the whole unit again.
        var existingRecords = await _repository
            .GetListEnlistedAsync(
                unitOfWork,
                values.Keys.ToHashSet(StringComparer.Ordinal),
                providerName,
                providerKey,
                cancellationToken
            )
            .ConfigureAwait(false);

        var changes = _PlanChanges(values, existingRecords, providerName, providerKey);

        await _repository
            .SaveEnlistedAsync(unitOfWork, changes.Inserted, changes.Updated, changes.Deleted, cancellationToken)
            .ConfigureAwait(false);

        SettingValueCacheInvalidation.SyncAfterCommit(
            unitOfWork,
            cache,
            _repository,
            [.. values.Keys],
            providerName,
            providerKey,
            _cacheExpiration,
            logger
        );
    }

    /// <inheritdoc/>
    public async Task<string> SetAllVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNullOrEmpty(values);
        Argument.IsNotNull(providerName);
        Argument.IsNotNull(expectedVersion);
        _EnsureKey(providerName, providerKey);
        _EnsureNames(values.Keys);

        var names = values.Keys.ToHashSet(StringComparer.Ordinal);
        string version;

        try
        {
            // One attempt, like SetAllEnlistedAsync.
            var existingRecords = await _repository
                .GetListEnlistedAsync(unitOfWork, names, providerName, providerKey, cancellationToken)
                .ConfigureAwait(false);

            // The repository checks the version again once it holds the group, but it cannot tell which rows the changes
            // were planned from. Rows that differ here and are restored before the hold would pass that later check
            // with a plan that no longer writes the requested values.
            _EnsureVersion(
                SettingValueVersion.Compute(providerName, providerKey, names, existingRecords),
                expectedVersion
            );

            var changes = _PlanChanges(values, existingRecords, providerName, providerKey);

            version = await _repository
                .SaveIfVersionEnlistedAsync(
                    unitOfWork,
                    names,
                    providerName,
                    providerKey,
                    expectedVersion,
                    changes.Inserted,
                    changes.Updated,
                    changes.Deleted,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception exception)
            when (!cancellationToken.IsCancellationRequested && RelationalFaults.IsConcurrencyConflict(exception))
        {
            // The failed statement may have ended the unit's transaction, so nothing can be read again to tell whether
            // the version changed. The caller reads the group again either way.
            throw new DBConcurrencyException("The setting values changed after the version was read.", exception);
        }

        SettingValueCacheInvalidation.SyncAfterCommit(
            unitOfWork,
            cache,
            _repository,
            [.. names],
            providerName,
            providerKey,
            _cacheExpiration,
            logger
        );

        return version;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> DeleteEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        _EnsureKey(providerName, providerKey);

        var records = await _repository
            .GetListEnlistedAsync(unitOfWork, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        if (records.Count > 0)
        {
            await _repository.SaveEnlistedAsync(unitOfWork, [], [], records, cancellationToken).ConfigureAwait(false);
        }

        var removedNames = records.ConvertAll(static x => x.Name);

        unitOfWork.OnCompleted(async () =>
        {
            if (removedNames.Count > 0)
            {
                await SettingValueCacheInvalidation
                    .SyncOrRemoveAsync(
                        cache,
                        _repository,
                        removedNames,
                        providerName,
                        providerKey,
                        _cacheExpiration,
                        logger
                    )
                    .ConfigureAwait(false);
            }

            try
            {
                await _ClearEntriesWithoutRowAsync(
                        [.. removedNames],
                        providerName,
                        providerKey,
                        definitions: null,
                        CancellationToken.None
                    )
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The commit is durable; a cache-check fault must not fail post-commit callbacks.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                logger.LogFailedToCheckSettingCacheAfterDelete(exception);
            }
        });

        return removedNames;
    }

    /// <inheritdoc/>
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
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted setting delete");

            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var records = await _repository
            .GetListEnlistedAsync(unitOfWork, providerName, distinctKeys, cancellationToken)
            .ConfigureAwait(false);

        return await _DeleteGroupedEnlistedAsync(unitOfWork, records, providerName, distinctKeys, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(unitOfWork);
        SettingValueScopeValidation.ValidatePrefixScope(providerName, providerKeyPrefix);
        SettingValueScopeValidation.EnsurePrefixDeleteAllowed(providerName);

        var records = await _repository
            .GetListByProviderKeyPrefixEnlistedAsync(unitOfWork, providerName, providerKeyPrefix, cancellationToken)
            .ConfigureAwait(false);

        return await _DeleteGroupedEnlistedAsync(unitOfWork, records, providerName, settleKeys: null, cancellationToken)
            .ConfigureAwait(false);
    }

    private static HashSet<string> _EnsureProviderKeys(string providerName, IReadOnlyCollection<string> providerKeys)
    {
        SettingValueScopeValidation.ValidateProviderKeysScope(providerName, providerKeys);

        var distinctKeys = new HashSet<string>(providerKeys.Count, StringComparer.Ordinal);

        foreach (var providerKey in providerKeys)
        {
            distinctKeys.Add(providerKey);
        }

        return distinctKeys;
    }

    private static Dictionary<string, List<string>> _GroupRemovedNames(List<SettingValueRecord> records)
    {
        var grouped = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var record in records)
        {
            if (record.ProviderKey is null)
            {
                continue;
            }

            if (!grouped.TryGetValue(record.ProviderKey, out var names))
            {
                names = [];
                grouped[record.ProviderKey] = names;
            }

            if (!names.Contains(record.Name, StringComparer.Ordinal))
            {
                names.Add(record.Name);
            }
        }

        return grouped;
    }

    private static Dictionary<string, IReadOnlyList<string>> _FreezeGroupedNames(
        Dictionary<string, List<string>> grouped
    )
    {
        var frozen = new Dictionary<string, IReadOnlyList<string>>(grouped.Count, StringComparer.Ordinal);

        foreach (var (providerKey, names) in grouped)
        {
            if (names.Count > 0)
            {
                frozen[providerKey] = names;
            }
        }

        return frozen;
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> _DeleteGroupedAsync(
        List<SettingValueRecord> records,
        string providerName,
        IReadOnlyCollection<string>? settleKeys,
        CancellationToken cancellationToken
    )
    {
        var removedByKey = _GroupRemovedNames(records);
        var keysToSettle = settleKeys ?? (IReadOnlyCollection<string>)removedByKey.Keys;

        if (records.Count > 0)
        {
            await _repository.DeleteAsync(records, cancellationToken).ConfigureAwait(false);

            // The delete is durable, so a caller that stops waiting must not leave its values cached.
            cancellationToken = CancellationToken.None;
        }

        if (keysToSettle.Count == 0)
        {
            return _FreezeGroupedNames(removedByKey);
        }

        ExceptionDispatchInfo? firstFailure = null;

        // Sync deleted rows across every affected key first so a fault on one key never leaves later keys stale.
        foreach (var (providerKey, removedNames) in removedByKey)
        {
            try
            {
                await SettingValueCacheInvalidation
                    .SyncOrRemoveThenThrowAsync(
                        cache,
                        _repository,
                        removedNames,
                        providerName,
                        providerKey,
                        _cacheExpiration,
                        logger
                    )
                    .ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Continue settling remaining keys before rethrowing the first cache fault.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                firstFailure ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        IReadOnlyList<SettingDefinition>? definitions = null;

        try
        {
            definitions = await definitionManager.GetAllAsync(cancellationToken).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Report all committed deletes and rethrow the first failure below.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            firstFailure ??= ExceptionDispatchInfo.Capture(exception);
        }

        if (definitions is not null)
        {
            foreach (var providerKey in keysToSettle)
            {
                var changedNames = removedByKey.TryGetValue(providerKey, out var existing) ? existing : [];

                try
                {
                    await _ClearEntriesWithoutRowAsync(
                            changedNames,
                            providerName,
                            providerKey,
                            definitions,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                }
#pragma warning disable CA1031 // Continue settling remaining keys before rethrowing the first cache fault.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    firstFailure ??= ExceptionDispatchInfo.Capture(exception);
                }

                if (changedNames.Count > 0)
                {
                    removedByKey[providerKey] = changedNames;
                }
            }
        }

        if (firstFailure is not null)
        {
            CommittedSettingDeletes.Report(removedByKey);
            firstFailure.Throw();
        }

        return _FreezeGroupedNames(removedByKey);
    }

    private async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> _DeleteGroupedEnlistedAsync(
        IUnitOfWork unitOfWork,
        List<SettingValueRecord> records,
        string providerName,
        IReadOnlyCollection<string>? settleKeys,
        CancellationToken cancellationToken
    )
    {
        var removedByKey = _GroupRemovedNames(records);
        var keysToSettle = settleKeys ?? (IReadOnlyCollection<string>)removedByKey.Keys;

        if (records.Count > 0)
        {
            await _repository.SaveEnlistedAsync(unitOfWork, [], [], records, cancellationToken).ConfigureAwait(false);
        }

        if (keysToSettle.Count == 0)
        {
            return _FreezeGroupedNames(removedByKey);
        }

        var frozen = _FreezeGroupedNames(removedByKey);

        unitOfWork.OnCompleted(async () =>
        {
            foreach (var (providerKey, removedNames) in frozen)
            {
                await SettingValueCacheInvalidation
                    .SyncOrRemoveAsync(
                        cache,
                        _repository,
                        removedNames,
                        providerName,
                        providerKey,
                        _cacheExpiration,
                        logger
                    )
                    .ConfigureAwait(false);
            }

            IReadOnlyList<SettingDefinition>? definitions;

            try
            {
                definitions = await definitionManager.GetAllAsync(CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The commit is durable; a cache-check fault must not fail post-commit callbacks.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                logger.LogFailedToCheckSettingCacheAfterDelete(exception);

                return;
            }

            foreach (var providerKey in keysToSettle)
            {
                var settled = frozen.TryGetValue(providerKey, out var names) ? [.. names] : new List<string>();

                try
                {
                    await _ClearEntriesWithoutRowAsync(
                            settled,
                            providerName,
                            providerKey,
                            definitions,
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
#pragma warning disable CA1031 // The commit is durable; a cache-check fault must not fail post-commit callbacks.
                catch (Exception exception)
#pragma warning restore CA1031
                {
                    logger.LogFailedToCheckSettingCacheAfterDelete(exception);
                }
            }
        });

        return frozen;
    }

    /// <summary>
    /// Whether the cache is known to put a memory tier in front of the remote one: it reports that tier in
    /// <see cref="ICacheEvents.Memory"/>, which only a hybrid cache has. A cache that reports none counts as remote,
    /// because an unneeded batch costs one read while an unneeded walk costs one per provider.
    /// </summary>
    internal bool HasInProcessCache => cache.Events.Memory is not null;

    /// <summary>
    /// Reads the cached values of several (name, provider, key) entries in one cache call, without loading misses.
    /// </summary>
    /// <remarks>
    /// A hit is exactly what <see cref="GetOrDefaultAsync"/> returns for that entry, so a caller may use it in place of
    /// that call and fall back to it only on a miss.
    /// </remarks>
    internal ValueTask<IDictionary<string, CacheValue<SettingValueCacheItem>>> GetCachedAsync(
        IEnumerable<string> cacheKeys,
        CancellationToken cancellationToken
    )
    {
        return cache.GetAllAsync(cacheKeys, cancellationToken);
    }

    #region Helpers

    /// <summary>Returns setting values from the cache, fetching and caching any misses from the repository.</summary>
    private async Task<List<SettingValue>> _GetCachedItemsAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var keyToName = new Dictionary<string, string>(names.Count, StringComparer.Ordinal);
        var cacheKeys = new List<string>(names.Count);

        foreach (var name in names)
        {
            var key = SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey);
            cacheKeys.Add(key);
            keyToName[key] = name;
        }

        var existCacheItemsMap = await cache.GetAllAsync(cacheKeys, cancellationToken).ConfigureAwait(false);
        var existCacheItems = existCacheItemsMap.ToList();

        if (existCacheItems.TrueForAll(x => x.Value.HasValue))
        {
            return existCacheItems.ConvertAll(item => new SettingValue(
                keyToName.TryGetValue(item.Key, out var n) ? n : _GetSettingNameFromCacheKey(item.Key),
                item.Value.Value?.Value
            ));
        }

        // Some cache items aren't found in the cache, get them from the database
        var notCacheNames = existCacheItems
            .Where(x => !x.Value.HasValue)
            .Select(x => keyToName.TryGetValue(x.Key, out var n) ? n : _GetSettingNameFromCacheKey(x.Key))
            .ToHashSet(StringComparer.Ordinal);

        var newCacheItemsMap = await _CacheSomeAsync(notCacheNames, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        var result = new List<SettingValue>(cacheKeys.Count);

        foreach (var cacheKey in cacheKeys)
        {
            var settingName = keyToName.TryGetValue(cacheKey, out var n) ? n : _GetSettingNameFromCacheKey(cacheKey);

            if (newCacheItemsMap.TryGetValue(cacheKey, out var newCachedValue))
            {
                result.Add(new SettingValue(settingName, newCachedValue.Value));

                continue;
            }

            if (existCacheItemsMap.TryGetValue(cacheKey, out var cacheItem))
            {
                result.Add(new SettingValue(settingName, cacheItem.Value?.Value));

                continue;
            }

            result.Add(new SettingValue(settingName, Value: null));
        }

        return result;
    }

    /// <summary>Fetches the specified setting names from the repository and populates the cache.</summary>
    private async Task<Dictionary<string, SettingValueCacheItem>> _CacheSomeAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        using var loadLock = await _LoadLock
            .LockAsync($"{providerName}\n{providerKey}", cancellationToken)
            .ConfigureAwait(false);

        var keyToName = new Dictionary<string, string>(names.Count, StringComparer.Ordinal);
        var cacheKeys = new List<string>(names.Count);

        foreach (var name in names)
        {
            var cacheKey = SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey);
            cacheKeys.Add(cacheKey);
            keyToName[cacheKey] = name;
        }

        var recheckedMap = await cache.GetAllAsync(cacheKeys, cancellationToken).ConfigureAwait(false);
        var cacheItems = new Dictionary<string, SettingValueCacheItem>(names.Count, StringComparer.Ordinal);
        var stillMissedNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var cacheKey in cacheKeys)
        {
            if (recheckedMap.TryGetValue(cacheKey, out var cached) && cached.HasValue)
            {
                cacheItems[cacheKey] = cached.Value ?? new SettingValueCacheItem(value: null);

                continue;
            }

            _ = stillMissedNames.Add(keyToName[cacheKey]);
        }

        if (stillMissedNames.Count == 0)
        {
            return cacheItems;
        }

        var definitions = await _GetDbSettingDefinitionsAsync(stillMissedNames, cancellationToken)
            .ConfigureAwait(false);
        var dbValuesMap = await _GetProviderValuesMapAsync(
                stillMissedNames,
                providerName,
                providerKey,
                cancellationToken
            )
            .ConfigureAwait(false);

        var itemsToFill = new Dictionary<string, SettingValueCacheItem>(StringComparer.Ordinal);

        foreach (var definition in definitions)
        {
            var cacheKey = SettingValueCacheItem.CalculateCacheKey(definition.Name, providerName, providerKey);
            var settingValue = dbValuesMap.GetOrDefault(definition.Name);
            var item = new SettingValueCacheItem(settingValue);
            itemsToFill[cacheKey] = item;
            cacheItems[cacheKey] = item;
        }

        await SettingValueCacheInvalidation
            .FillAbsentAsync(cache, itemsToFill, _cacheExpiration, cancellationToken)
            .ConfigureAwait(false);

        return cacheItems;
    }

    /// <summary>Loads all settings for the provider/key into the cache and returns the value for <c>nameToFind</c>.</summary>
    private async Task<string?> _CacheAllAndGetAsync(
        string providerName,
        string? providerKey,
        string nameToFind,
        CancellationToken cancellationToken
    )
    {
        using var loadLock = await _LoadLock
            .LockAsync($"{providerName}\n{providerKey}", cancellationToken)
            .ConfigureAwait(false);

        var cached = await cache
            .GetAsync(SettingValueCacheItem.CalculateCacheKey(nameToFind, providerName, providerKey), cancellationToken)
            .ConfigureAwait(false);

        if (cached.HasValue)
        {
            return cached.Value?.Value;
        }

        var definitions = await definitionManager.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var dbValuesMap = await _GetProviderValuesMapAsync(providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);

        Dictionary<string, SettingValueCacheItem> cacheItems = [with(StringComparer.Ordinal)];
        string? settingValueToFind = null;

        foreach (var settingDefinition in definitions)
        {
            var cacheKey = SettingValueCacheItem.CalculateCacheKey(settingDefinition.Name, providerName, providerKey);
            var settingValue = dbValuesMap.GetOrDefault(settingDefinition.Name);
            var settingValueCacheItem = new SettingValueCacheItem(settingValue);
            cacheItems[cacheKey] = settingValueCacheItem;

            if (string.Equals(settingDefinition.Name, nameToFind, StringComparison.Ordinal))
            {
                settingValueToFind = settingValue;
            }
        }

        await SettingValueCacheInvalidation
            .FillAbsentAsync(cache, cacheItems, _cacheExpiration, cancellationToken)
            .ConfigureAwait(false);

        return settingValueToFind;
    }

    /// <summary>Returns setting definitions that match the requested <paramref name="names"/>.</summary>
    private async Task<IEnumerable<SettingDefinition>> _GetDbSettingDefinitionsAsync(
        HashSet<string> names,
        CancellationToken cancellationToken = default
    )
    {
        if (names.Count == 0)
        {
            return [];
        }

        var definitions = await definitionManager.GetAllAsync(cancellationToken).ConfigureAwait(false);

        return definitions.Where(definition => names.Contains(definition.Name));
    }

    /// <summary>Extracts the setting name from a cache key, throwing if the key is malformed.</summary>
    /// <exception cref="InvalidOperationException">The <paramref name="key"/> does not match the expected cache key format.</exception>
    private static string _GetSettingNameFromCacheKey(string key)
    {
        var settingName = SettingValueCacheItem.GetSettingNameFromCacheKey(key);
        Ensure.True(settingName is not null, $"Invalid setting cache key `{key}` setting name not found");

        return settingName;
    }

    /// <summary>Fetches all stored values for a provider/key pair and returns them as a name-to-value map.</summary>
    private async Task<Dictionary<string, string>> _GetProviderValuesMapAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var dbValues = await _repository
            .GetListAsync(providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);
        return dbValues.ToDictionary(s => s.Name, s => s.Value, StringComparer.Ordinal);
    }

    /// <summary>Fetches stored values for the given <paramref name="names"/> under a provider/key pair and returns them as a name-to-value map.</summary>
    private async Task<Dictionary<string, string>> _GetProviderValuesMapAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        var dbValues = await _repository
            .GetListAsync(names, providerName, providerKey, cancellationToken)
            .ConfigureAwait(false);
        return dbValues.ToDictionary(s => s.Name, s => s.Value, StringComparer.Ordinal);
    }

    #endregion
}

/// <summary>
/// Persistence and caching layer for raw setting values. Abstracts repository access and manages
/// the <see cref="SettingValueCacheItem"/> cache so callers never interact with the store directly.
/// </summary>
/// <remarks>
/// Every member throws <see cref="ArgumentException"/> before touching storage when a setting name, provider name, or
/// provider key is text some provider would not keep unchanged: surrounding white space (SQL Server ignores trailing spaces when
/// it compares keys, so <c>"acme"</c> and <c>"acme "</c> would address one row there and two on PostgreSQL), a NUL
/// character (PostgreSQL cannot store it), or an unpaired UTF-16 surrogate (SqlClient rewrites it to U+FFFD, merging
/// distinct keys). See <c>Argument.IsPortableKey</c>.
/// <para>
/// Core store members and <see cref="SetAllVersionedEnlistedAsync" /> are required on every implementation; the other
/// versioned and enlisted (<c>*EnlistedAsync</c>) members default to throwing <see cref="NotSupportedException" />.
/// </para>
/// </remarks>
public interface ISettingValueStore
{
    /// <summary>Returns the stored value for the given setting, provider, and key, or <see langword="null"/> if not set.</summary>
    /// <param name="name">The setting name.</param>
    /// <param name="providerName">The provider name (e.g. <c>Global</c>, <c>Tenant</c>).</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/> for global providers.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The stored value, or <see langword="null"/> if not found.</returns>
    Task<string?> GetOrDefaultAsync(
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns all setting values stored for the given provider and key, bypassing the per-name cache.</summary>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>All persisted values for the provider/key pair.</returns>
    Task<List<SettingValue>> GetAllProviderValuesAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns the stored values for the specified setting <paramref name="names"/>.</summary>
    /// <param name="names">The set of setting names to retrieve.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A list of <see cref="SettingValue"/> entries; a <see langword="null"/> <c>Value</c> means the setting has no stored entry.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="names"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="names"/> is empty.</exception>
    Task<List<SettingValue>> GetAllAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>Persists or updates the value for a setting.</summary>
    /// <param name="name">The setting name.</param>
    /// <param name="value">The value to store.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    Task SetAsync(
        string name,
        string value,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Stores or clears several setting values under one provider scope in a single repository transaction:
    /// either every value changes or none does.
    /// </summary>
    /// <remarks>
    /// When another writer inserts or deletes one of these rows between the read and the save, the save fails as a
    /// whole; the store then reads the rows again, plans the batch against them, and retries, up to three attempts.
    /// The last writer's value wins. Any other failure is rethrown unchanged.
    /// </remarks>
    /// <param name="values">
    /// The values keyed by setting name. A <see langword="null"/> value removes the stored entry for that setting.
    /// </param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    Task SetAllAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>Removes the stored value for a setting and invalidates its cache entry.</summary>
    /// <param name="name">The setting name.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    Task DeleteAsync(
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every value stored under <paramref name="providerName"/> and <paramref name="providerKey"/> in one
    /// repository delete and refreshes their cache entries in one batch.
    /// </summary>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// The names whose values were deleted, and the names whose cached value an earlier failed delete left behind and
    /// this call cleared; empty when there were none.
    /// </returns>
    Task<IReadOnlyList<string>> DeleteAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every value stored under all specified <paramref name="providerKeys"/> of
    /// <paramref name="providerName"/> in one repository delete and refreshes their cache entries.
    /// </summary>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKeys">The provider-scoped keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The deleted setting names grouped by affected provider key; empty when none existed.</returns>
    /// <exception cref="NotSupportedException">This store does not implement bulk deletion.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException(
            $"{GetType().Name} does not implement deleting multiple provider targets' setting values."
        );
    }

    /// <summary>
    /// Deletes every value whose provider key starts with <paramref name="providerKeyPrefix"/> for
    /// <paramref name="providerName"/> in one repository delete and refreshes their cache entries.
    /// </summary>
    /// <param name="providerName">The custom composite-key provider name.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix to match.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The deleted setting names grouped by affected provider key; empty when none matched.</returns>
    /// <exception cref="NotSupportedException">
    /// <paramref name="providerName"/> is a built-in single-identity provider (<c>"Global"</c>, <c>"Tenant"</c>,
    /// <c>"Edition"</c>, or <c>"User"</c>), or this store does not implement prefix deletion.
    /// </exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException(
            $"{GetType().Name} does not implement deleting setting values by provider key prefix."
        );
    }

    /// <summary>
    /// Reads the stored values of <paramref name="names"/> in one scope straight from the repository, with the group's
    /// version.
    /// </summary>
    /// <param name="names">The setting names of the group.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// One entry per name, holding the stored (still encrypted) value or <see langword="null"/>, and the version that
    /// <see cref="SettingValueVersion.Compute"/> gives the stored records.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="names"/> is empty.</exception>
    /// <exception cref="NotSupportedException">This store cannot read a versioned group.</exception>
    Task<VersionedSettingValues> GetAllVersionedAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotVersioned();
    }

    /// <summary>
    /// Writes the same changes as <see cref="SetAllAsync"/>, but only while the group of the dictionary's names still
    /// has <paramref name="expectedVersion"/>.
    /// </summary>
    /// <remarks>
    /// The names must be the same set <see cref="GetAllVersionedAsync"/> read, or the version cannot match. A failure
    /// that leaves the version unchanged, such as a spurious serialization failure, is tried again, up to three
    /// attempts.
    /// </remarks>
    /// <param name="values">The values keyed by setting name; a <see langword="null"/> value removes the stored entry.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="expectedVersion">The version <see cref="GetAllVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="ArgumentException"><paramref name="values"/> is empty.</exception>
    /// <exception cref="DBConcurrencyException">The group changed after <paramref name="expectedVersion"/> was read.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot write a versioned group.</exception>
    Task<string> SetAllVersionedAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotVersioned();
    }

    /// <summary>
    /// Reads the stored value inside <paramref name="unitOfWork" />'s transaction, bypassing the cache, so a value the
    /// unit already wrote is seen.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="name">The setting name.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The stored value, or <see langword="null"/> when the scope stores none.</returns>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task<string?> GetOrDefaultEnlistedAsync(
        IUnitOfWork unitOfWork,
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Reads the stored values of <paramref name="names"/> inside <paramref name="unitOfWork" />'s transaction,
    /// bypassing the cache, so values the unit already wrote are seen.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="names">The setting names to retrieve.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A list of <see cref="SettingValue"/> entries; a <see langword="null"/> <c>Value</c> means no stored entry.</returns>
    /// <exception cref="ArgumentException"><paramref name="names"/> is empty.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task<List<SettingValue>> GetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Writes several values for one scope inside <paramref name="unitOfWork" />'s transaction: the same writes as
    /// <see cref="SetAllAsync"/> in one attempt, with the cache cleared after the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="values">The values; a <see langword="null"/> value deletes the stored value.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task SetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Deletes every value of one scope inside <paramref name="unitOfWork" />'s transaction, and clears their cache
    /// entries after the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The names whose values were deleted; empty when the scope stored none.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot run inside a unit of work.</exception>
    Task<IReadOnlyList<string>> DeleteEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Deletes every value stored under all specified <paramref name="providerKeys"/> inside
    /// <paramref name="unitOfWork" />'s transaction, and refreshes their cache entries after the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKeys">The provider-scoped keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The deleted setting names grouped by affected provider key; empty when none existed.</returns>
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
    /// Deletes every value whose provider key starts with <paramref name="providerKeyPrefix"/> inside
    /// <paramref name="unitOfWork" />'s transaction, and refreshes their cache entries after the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The custom composite-key provider name.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix to match.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The deleted setting names grouped by affected provider key; empty when none matched.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="providerName"/> is a built-in single-identity provider (<c>"Global"</c>, <c>"Tenant"</c>,
    /// <c>"Edition"</c>, or <c>"User"</c>), or this store or its repository cannot run inside a unit of work.
    /// </exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        throw _NotEnlistable();
    }

    /// <summary>
    /// Writes the same changes as <see cref="SetAllEnlistedAsync"/>, but only while the group of the dictionary's names
    /// still has <paramref name="expectedVersion"/>, and keeps other writers off the group until the unit ends.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="values">The values keyed by setting name; a <see langword="null"/> value removes the stored entry.</param>
    /// <param name="providerName">The provider name.</param>
    /// <param name="providerKey">The provider-scoped key, or <see langword="null"/>.</param>
    /// <param name="expectedVersion">The version <see cref="GetAllVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The group's version after the write, computed inside the unit's transaction.</returns>
    /// <exception cref="ArgumentException"><paramref name="values"/> is empty.</exception>
    /// <exception cref="DBConcurrencyException">
    /// The group changed after <paramref name="expectedVersion"/> was read, or the write lost to a concurrent one. The
    /// unit can only be rolled back.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    /// <exception cref="NotSupportedException">This store or its repository cannot write a versioned group inside a unit of work.</exception>
    Task<string> SetAllVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    );

    private static NotSupportedException _NotEnlistable()
    {
        return new NotSupportedException("The configured setting value store cannot run inside a unit of work.");
    }

    private static NotSupportedException _NotVersioned()
    {
        return new NotSupportedException("The configured setting value store cannot read or write a versioned group.");
    }
}
