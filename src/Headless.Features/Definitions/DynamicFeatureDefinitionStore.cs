// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization.Metadata;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Serializer;
using Headless.Serializer.Modifiers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nito.AsyncEx;

namespace Headless.Features;

/// <summary>
/// <see cref="IDynamicFeatureDefinitionStore"/> implementation that reads feature definitions from a database-backed
/// repository and caches them in-process. Changes are coordinated across application instances via a distributed
/// cache stamp and a distributed lock.
/// </summary>
internal sealed class DynamicFeatureDefinitionStore(
    IFeatureDefinitionRecordRepository repository,
    IStaticFeatureDefinitionStore staticStore,
    IFeatureDefinitionSerializer serializer,
    ICache distributedCache,
    IDistributedLock distributedLockProvider,
    IGuidGenerator guidGenerator,
    IHostIdentityAccessor application,
    IOptions<FeatureManagementOptions> optionsAccessor,
    IOptions<FeatureManagementProvidersOptions> providersAccessor,
    TimeProvider timeProvider,
    ILogger<DynamicFeatureDefinitionStore>? logger = null
) : IDynamicFeatureDefinitionStore, IDisposable
{
    private readonly ILogger<DynamicFeatureDefinitionStore> _logger = logger
        ?? NullLogger<DynamicFeatureDefinitionStore>.Instance;
    private readonly FeatureManagementOptions _options = optionsAccessor.Value;
    private readonly FeatureManagementProvidersOptions _providers = providersAccessor.Value;

    /// <summary>
    /// A lock key for the application features update to allow only one instance to try
    /// to save the changes at a time.
    /// </summary>
    private readonly string _appSaveLockKey = $"features:{application.ApplicationName}_update_lock";

    /// <summary>A hash of the application features to check if there are changes and need to save them.</summary>
    private readonly string _appSaveFeaturesHashCacheKey = $"features:{application.ApplicationName}_hash";

    #region Get Methods

    /// <inheritdoc/>
    public async Task<FeatureDefinition?> GetOrDefaultAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!_options.IsDynamicFeatureStoreEnabled)
        {
            return null;
        }

        // Fast path: lock-free read if cache is fresh
        if (!_IsUpdateMemoryCacheRequired())
        {
            var cache = _featureMemoryCache; // Eventual consistency: may read stale data if cache invalidated after freshness check
            return cache.GetValueOrDefault(name);
        }

        // Slow path: acquire lock and refresh if needed
        using (await _syncSemaphore.LockAsync(cancellationToken).ConfigureAwait(false))
        {
            await _EnsureMemoryCacheIsUptoDateAsync(cancellationToken).ConfigureAwait(false);

            var cache = _featureMemoryCache; // Capture local reference
            return cache.GetValueOrDefault(name);
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FeatureDefinition>> GetFeaturesAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.IsDynamicFeatureStoreEnabled)
        {
            return [];
        }

        // Fast path: lock-free read if cache is fresh
        if (!_IsUpdateMemoryCacheRequired())
        {
            return _featureListCache; // Eventual consistency: may read stale data if cache invalidated after freshness check
        }

        // Slow path: acquire lock and refresh if needed
        using (await _syncSemaphore.LockAsync(cancellationToken).ConfigureAwait(false))
        {
            await _EnsureMemoryCacheIsUptoDateAsync(cancellationToken).ConfigureAwait(false);

            return _featureListCache;
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<FeatureGroupDefinition>> GetGroupsAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (!_options.IsDynamicFeatureStoreEnabled)
        {
            return [];
        }

        // Fast path: lock-free read if cache is fresh
        if (!_IsUpdateMemoryCacheRequired())
        {
            return _groupListCache; // Eventual consistency: may read stale data if cache invalidated after freshness check
        }

        // Slow path: acquire lock and refresh if needed
        using (await _syncSemaphore.LockAsync(cancellationToken).ConfigureAwait(false))
        {
            await _EnsureMemoryCacheIsUptoDateAsync(cancellationToken).ConfigureAwait(false);

            return _groupListCache;
        }
    }

    #endregion

    #region Get Helpers

    private const long _NeverCheckedTimestamp = long.MinValue;
    private string? _cacheStamp;
    private long _lastCheckTimestamp = _NeverCheckedTimestamp;
    private readonly SemaphoreSlim _syncSemaphore = new(1, 1);
    private volatile ImmutableDictionary<string, FeatureDefinition> _featureMemoryCache = ImmutableDictionary<
        string,
        FeatureDefinition
    >.Empty.WithComparers(StringComparer.Ordinal);

    // List projections rebuilt alongside the feature dictionary. Callers ask for the whole
    // catalog on every feature check, and materializing it per call dominated the lock-free read path.
    private volatile IReadOnlyList<FeatureGroupDefinition> _groupListCache = [];
    private volatile IReadOnlyList<FeatureDefinition> _featureListCache = [];

    private async Task _EnsureMemoryCacheIsUptoDateAsync(CancellationToken cancellationToken)
    {
        if (!_IsUpdateMemoryCacheRequired())
        {
            return; // Get the latest feature with a small delay for optimization
        }

        var cacheStamp = await _GetOrSetDistributedCacheStampAsync(cancellationToken).ConfigureAwait(false);

        if (string.Equals(cacheStamp, _cacheStamp, StringComparison.Ordinal))
        {
            Volatile.Write(ref _lastCheckTimestamp, timeProvider.GetTimestamp());

            return;
        }

        await _UpdateInMemoryStoreCacheAsync(cancellationToken).ConfigureAwait(false);
        _cacheStamp = cacheStamp;
        // Release-publish after the cache swaps so lock-free readers observing the fresh timestamp see the new caches.
        Volatile.Write(ref _lastCheckTimestamp, timeProvider.GetTimestamp());
    }

    private async Task<string> _GetOrSetDistributedCacheStampAsync(CancellationToken cancellationToken)
    {
        var cacheKey = _options.CommonFeaturesUpdatedStampCacheKey;
        var cachedStamp = await distributedCache.GetAsync<string>(cacheKey, cancellationToken).ConfigureAwait(false);

        if (!cachedStamp.IsNull)
        {
            return cachedStamp.Value;
        }

        await using var distributedLock = await distributedLockProvider
            .TryAcquireAsync(
                resource: _options.CrossApplicationsCommonLockKey,
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = _options.CrossApplicationsCommonLockExpiration,
                    AcquireTimeout = _options.CrossApplicationsCommonLockAcquireTimeout,
                },
                cancellationToken
            )
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException(
                "Could not acquire distributed lock for feature definition common stamp check!"
            ); // This request will fail

        cancellationToken.ThrowIfCancellationRequested();

        cachedStamp = await distributedCache.GetAsync<string>(cacheKey, cancellationToken).ConfigureAwait(false);

        if (!cachedStamp.IsNull)
        {
            return cachedStamp.Value;
        }

        return await _ChangeCommonStampAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task _UpdateInMemoryStoreCacheAsync(CancellationToken cancellationToken)
    {
        var featureGroupRecords = await repository.GetGroupsListAsync(cancellationToken).ConfigureAwait(false);
        var featureRecords = await repository.GetFeaturesListAsync(cancellationToken).ConfigureAwait(false);

        // Build new caches instead of mutating existing ones
        var newGroupCache = ImmutableDictionary.CreateBuilder<string, FeatureGroupDefinition>(StringComparer.Ordinal);
        var newFeatureCache = ImmutableDictionary.CreateBuilder<string, FeatureDefinition>(StringComparer.Ordinal);

        var context = new FeatureDefinitionContext(JsonConstants.DefaultStorageJsonOptions);

        // Pre-group once: the per-group scans and the recursive per-record ParentName scans over the full
        // record list are O(records²) for large feature sets. Lookups preserve source order per key.
        var featuresByGroup = featureRecords.ToLookup(p => p.GroupName, StringComparer.Ordinal);
        var featuresByParent = featureRecords
            .Where(p => p.ParentName is not null)
            .ToLookup(p => p.ParentName!, StringComparer.Ordinal);
        var storedFeatureNames = featureRecords.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var featureGroupRecord in featureGroupRecords)
        {
            var featureGroup = context.AddGroup(featureGroupRecord.Name, featureGroupRecord.DisplayName);

            newGroupCache[featureGroup.Name] = featureGroup;

            foreach (var property in featureGroupRecord.ExtraProperties)
            {
                featureGroup[property.Key] = property.Value;
            }

            foreach (var featureRecord in featuresByGroup[featureGroup.Name])
            {
                if (featureRecord.ParentName is null)
                {
                    _UpdateInMemoryStoreCacheAddFeatureRecursively(
                        featureGroup,
                        featureRecord,
                        featuresByParent,
                        newFeatureCache
                    );
                }
                else if (!storedFeatureNames.Contains(featureRecord.ParentName))
                {
                    _logger.LogOrphanedFeatureDefinition(
                        featureRecord.Name,
                        featureRecord.ParentName,
                        featureGroup.Name
                    );

                    _UpdateInMemoryStoreCacheAddFeatureRecursively(
                        featureGroup,
                        featureRecord,
                        featuresByParent,
                        newFeatureCache
                    );
                }
            }
        }

        var groups = newGroupCache.ToImmutable();
        var features = newFeatureCache.ToImmutable();

        // Swap references to new immutable caches. Each assignment is atomic, but the updates are not atomic as a unit,
        // so readers may briefly observe one cache updated while the other is stale. This transient state is acceptable here.
        _featureMemoryCache = features;
        _groupListCache = [.. groups.Values];
        _featureListCache = [.. features.Values];
    }

    private static void _UpdateInMemoryStoreCacheAddFeatureRecursively(
        ICanAddChildFeature featureContainer,
        FeatureDefinitionRecord featureRecord,
        ILookup<string, FeatureDefinitionRecord> featuresByParent,
        ImmutableDictionary<string, FeatureDefinition>.Builder featureCacheBuilder
    )
    {
        var feature = featureContainer.AddChild(
            // The record holds stored text, which a string key takes as it is.
            Feature.FromRuntimeName<string?>(featureRecord.Name),
            featureRecord.DefaultValue,
            new()
            {
                DisplayName = featureRecord.DisplayName,
                Description = featureRecord.Description,
                IsVisibleToClients = featureRecord.IsVisibleToClients,
                IsAvailableToHost = featureRecord.IsAvailableToHost,
            }
        );

        featureCacheBuilder[feature.Name] = feature;

        if (!featureRecord.Providers.IsNullOrWhiteSpace())
        {
            feature.Providers.AddRange(featureRecord.Providers.Split(','));
        }

        foreach (var property in featureRecord.ExtraProperties)
        {
            feature[property.Key] = property.Value;
        }

        foreach (var subFeature in featuresByParent[featureRecord.Name])
        {
            _UpdateInMemoryStoreCacheAddFeatureRecursively(feature, subFeature, featuresByParent, featureCacheBuilder);
        }
    }

    private bool _IsUpdateMemoryCacheRequired()
    {
        var lastCheckTimestamp = Volatile.Read(ref _lastCheckTimestamp);

        if (lastCheckTimestamp == _NeverCheckedTimestamp)
        {
            return true;
        }

        var elapsedSinceLastCheck = timeProvider.GetElapsedTime(lastCheckTimestamp);

        return elapsedSinceLastCheck < TimeSpan.Zero
            || elapsedSinceLastCheck >= _options.DynamicDefinitionsMemoryCacheExpiration;
    }

    /// <summary>Releases the internal semaphore used to synchronize in-process cache refreshes.</summary>
    public void Dispose()
    {
        _syncSemaphore.Dispose();
    }

    #endregion

    #region Save Method

    /// <inheritdoc/>
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await using var appDistributedLock = await distributedLockProvider
            .TryAcquireAsync(
                _appSaveLockKey,
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = _options.ApplicationSaveLockExpiration,
                    AcquireTimeout = _options.ApplicationSaveLockAcquireTimeout,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (appDistributedLock is null)
        {
            return; // Another application instance is already doing it
        }

        cancellationToken.ThrowIfCancellationRequested();

        // NOTE: This can be further optimized by using 4 cache values for:
        // Groups, features, deleted groups and deleted features.
        // But the code would be more complex.
        // This is enough for now.

        var cachedHash = await distributedCache
            .GetAsync<string>(_appSaveFeaturesHashCacheKey, cancellationToken)
            .ConfigureAwait(false);
        var groups = await staticStore.GetGroupsAsync(cancellationToken).ConfigureAwait(false);
        var (featureGroupRecords, featureRecords) = serializer.Serialize(groups);

        var currentHash = _CalculateHash(
            featureGroupRecords,
            featureRecords,
            _providers.DeletedFeatureGroups,
            _providers.DeletedFeatures
        );

        if (string.Equals(cachedHash.Value, currentHash, StringComparison.Ordinal))
        {
            return; // No changes
        }

        await using var commonDistributedLock = await distributedLockProvider
            .TryAcquireAsync(
                resource: _options.CrossApplicationsCommonLockKey,
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = _options.CrossApplicationsCommonLockExpiration,
                    AcquireTimeout = _options.CrossApplicationsCommonLockAcquireTimeout,
                },
                cancellationToken
            )
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Could not acquire distributed lock for saving static features!"); // It will re-try

        var (newGroups, changedGroups, deletedGroups) = await _DiffFeatureGroupsAsync(
                featureGroupRecords,
                cancellationToken
            )
            .ConfigureAwait(false);

        var (newFeatures, changedFeatures, deletedFeatures) = await _DiffFeaturesAsync(
                featureRecords,
                cancellationToken
            )
            .ConfigureAwait(false);

        var updatedGroups = changedGroups.ConvertAll(static change =>
        {
            change.Stored.Patch(change.Declared);

            return change.Stored;
        });
        var updatedFeatures = changedFeatures.ConvertAll(static change =>
        {
            change.Stored.Patch(change.Declared);

            return change.Stored;
        });

        var hasChangesInGroups = newGroups.Count != 0 || updatedGroups.Count != 0 || deletedGroups.Count != 0;
        var hasChangesInFeatures = newFeatures.Count != 0 || updatedFeatures.Count != 0 || deletedFeatures.Count != 0;

        if (hasChangesInGroups || hasChangesInFeatures)
        {
            await repository
                .SaveAsync(
                    newGroups,
                    updatedGroups,
                    deletedGroups,
                    newFeatures,
                    updatedFeatures,
                    deletedFeatures,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // An earlier attempt may have committed the rows before failing to publish the stamp.
        await _ChangeCommonStampAsync(cancellationToken).ConfigureAwait(false);

        await distributedCache
            .UpsertAsync(
                _appSaveFeaturesHashCacheKey,
                currentHash,
                _options.FeaturesHashCacheExpiration,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reports whether the stored records already hold the application's static feature definitions, serialized as
    /// <see cref="SaveAsync"/> serializes them, and none of the configured deleted groups or features. Reads the records
    /// only: it writes nothing, takes no lock, and ignores the saved hash, so it reports what the store holds.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> when <see cref="SaveAsync"/> would change nothing.</returns>
    internal async Task<bool> HoldsStaticDefinitionsAsync(CancellationToken cancellationToken)
    {
        var groups = await staticStore.GetGroupsAsync(cancellationToken).ConfigureAwait(false);
        var (featureGroupRecords, featureRecords) = serializer.Serialize(groups);

        var (newGroups, changedGroups, deletedGroups) = await _DiffFeatureGroupsAsync(
                featureGroupRecords,
                cancellationToken
            )
            .ConfigureAwait(false);

        var (newFeatures, changedFeatures, deletedFeatures) = await _DiffFeaturesAsync(
                featureRecords,
                cancellationToken
            )
            .ConfigureAwait(false);

        return newGroups.Count == 0
            && changedGroups.Count == 0
            && deletedGroups.Count == 0
            && newFeatures.Count == 0
            && changedFeatures.Count == 0
            && deletedFeatures.Count == 0;
    }

    #endregion

    #region Save Helpers

    // Compares without patching, so the verify path can share it; SaveAsync patches each changed stored record.
    private async Task<(
        List<FeatureGroupDefinitionRecord> NewRecords,
        List<(FeatureGroupDefinitionRecord Stored, FeatureGroupDefinitionRecord Declared)> ChangedRecords,
        List<FeatureGroupDefinitionRecord> DeletedRecords
    )> _DiffFeatureGroupsAsync(
        IEnumerable<FeatureGroupDefinitionRecord> featureGroupRecords,
        CancellationToken cancellationToken
    )
    {
        var dbRecords = await repository.GetGroupsListAsync(cancellationToken).ConfigureAwait(false);
        var dbRecordsMap = dbRecords.ToDictionary(x => x.Name, StringComparer.Ordinal);

        var newRecords = new List<FeatureGroupDefinitionRecord>();
        var changedRecords = new List<(FeatureGroupDefinitionRecord Stored, FeatureGroupDefinitionRecord Declared)>();
        var deletedRecords = new List<FeatureGroupDefinitionRecord>();
        var declaredGroupNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var featureGroupRecord in featureGroupRecords)
        {
            declaredGroupNames.Add(featureGroupRecord.Name);
            var dbRecord = dbRecordsMap.GetOrDefault(featureGroupRecord.Name);

            if (dbRecord is null)
            {
                newRecords.Add(featureGroupRecord); // New

                continue;
            }

            if (featureGroupRecord.HasSameData(dbRecord))
            {
                continue; // Not changed
            }

            changedRecords.Add((dbRecord, featureGroupRecord)); // Changed
        }

        // Handle deleted records
        if (_providers.DeletedFeatureGroups.Count != 0)
        {
            deletedRecords.AddRange(
                dbRecords.Where(x =>
                    _providers.DeletedFeatureGroups.Contains(x.Name) && !declaredGroupNames.Contains(x.Name)
                )
            );
        }

        return (newRecords, changedRecords, deletedRecords);
    }

    private async Task<(
        List<FeatureDefinitionRecord> NewRecords,
        List<(FeatureDefinitionRecord Stored, FeatureDefinitionRecord Declared)> ChangedRecords,
        List<FeatureDefinitionRecord> DeletedRecords
    )> _DiffFeaturesAsync(IEnumerable<FeatureDefinitionRecord> featureRecords, CancellationToken cancellationToken)
    {
        var dbRecords = await repository.GetFeaturesListAsync(cancellationToken).ConfigureAwait(false);
        var dbRecordsMap = dbRecords.ToDictionary(x => x.Name, StringComparer.Ordinal);

        var newRecords = new List<FeatureDefinitionRecord>();
        var changedRecords = new List<(FeatureDefinitionRecord Stored, FeatureDefinitionRecord Declared)>();
        var deletedRecords = new List<FeatureDefinitionRecord>();
        var declaredFeatureNames = new HashSet<string>(StringComparer.Ordinal);

        // Handle new and changed records
        foreach (var featureRecord in featureRecords)
        {
            declaredFeatureNames.Add(featureRecord.Name);
            var dbRecord = dbRecordsMap.GetOrDefault(featureRecord.Name);

            if (dbRecord is null) // New
            {
                newRecords.Add(featureRecord);

                continue;
            }

            if (featureRecord.HasSameData(dbRecord)) // Not changed
            {
                continue;
            }

            changedRecords.Add((dbRecord, featureRecord)); // Changed
        }

        // Handle deleted records
        if (_providers.DeletedFeatures.Count != 0)
        {
            deletedRecords.AddRange(
                dbRecordsMap.Values.Where(x =>
                    _providers.DeletedFeatures.Contains(x.Name) && !declaredFeatureNames.Contains(x.Name)
                )
            );
        }

        if (_providers.DeletedFeatureGroups.Count != 0)
        {
            deletedRecords.AddIfNotContains(
                dbRecordsMap.Values.Where(x =>
                    _providers.DeletedFeatureGroups.Contains(x.GroupName) && !declaredFeatureNames.Contains(x.Name)
                )
            );
        }

        return (newRecords, changedRecords, deletedRecords);
    }

    private static string _CalculateHash(
        IReadOnlyCollection<FeatureGroupDefinitionRecord> featureGroupRecords,
        IReadOnlyCollection<FeatureDefinitionRecord> featureRecords,
        IEnumerable<string> deletedFeatureGroups,
        IEnumerable<string> deletedFeatures
    )
    {
        var stringBuilder = new StringBuilder();

        stringBuilder.Append("FeatureGroupRecords:");
        stringBuilder.AppendLine(JsonSerializer.Serialize(featureGroupRecords, _JsonSerializerOptions));

        stringBuilder.Append("FeatureRecords:");
        stringBuilder.AppendLine(JsonSerializer.Serialize(featureRecords, _JsonSerializerOptions));

        stringBuilder.Append("DeletedFeatureGroups:");
        stringBuilder.AppendLine(
            JsonSerializer.Serialize(deletedFeatureGroups.Order(StringComparer.Ordinal), _JsonSerializerOptions)
        );

        stringBuilder.Append("DeletedFeature:");
        stringBuilder.Append(
            JsonSerializer.Serialize(deletedFeatures.Order(StringComparer.Ordinal), _JsonSerializerOptions)
        );

        return stringBuilder.ToString().ToSha256();
    }

    private static readonly JsonSerializerOptions _JsonSerializerOptions = _CreateHashJsonSerializerOptions();

    private static JsonSerializerOptions _CreateHashJsonSerializerOptions()
    {
        return new()
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver
            {
                Modifiers =
                {
                    JsonPropertiesModifiers<FeatureGroupDefinitionRecord>.CreateIgnorePropertyModifyAction(x => x.Id),
                    JsonPropertiesModifiers<FeatureDefinitionRecord>.CreateIgnorePropertyModifyAction(x => x.Id),
                },
            },
        };
    }

    #endregion

    #region Helpers

    private async Task<string> _ChangeCommonStampAsync(CancellationToken cancellationToken)
    {
        var stamp = guidGenerator.Create().ToString("N");

        await distributedCache
            .UpsertAsync(
                _options.CommonFeaturesUpdatedStampCacheKey,
                stamp,
                _options.CommonFeaturesUpdatedStampCacheExpiration,
                cancellationToken
            )
            .ConfigureAwait(false);

        return stamp;
    }

    #endregion
}

/// <summary>Store for feature definitions that are defined dynamically from an external source such as a database.</summary>
public interface IDynamicFeatureDefinitionStore
{
    /// <summary>Returns the feature definition with the given <paramref name="name"/>, or <see langword="null"/> if not found.</summary>
    /// <param name="name">The unique feature name to look up.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The matching <see cref="FeatureDefinition"/>, or <see langword="null"/> when absent.</returns>
    Task<FeatureDefinition?> GetOrDefaultAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Returns all feature definitions held in this dynamic store.</summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A read-only list of all <see cref="FeatureDefinition"/> instances.</returns>
    Task<IReadOnlyList<FeatureDefinition>> GetFeaturesAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns all feature group definitions held in this dynamic store.</summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A read-only list of all <see cref="FeatureGroupDefinition"/> instances.</returns>
    Task<IReadOnlyList<FeatureGroupDefinition>> GetGroupsAsync(CancellationToken cancellationToken = default);

    /// <summary>Saves the application's static feature definitions into the dynamic store, creating, updating, or removing records as needed.</summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">Thrown when the distributed lock required for the save operation cannot be acquired.</exception>
    Task SaveAsync(CancellationToken cancellationToken = default);
}

internal static partial class DynamicFeatureDefinitionStoreLog
{
    [LoggerMessage(
        EventId = 3,
        EventName = "OrphanedFeatureDefinition",
        Level = LogLevel.Warning,
        Message = "Stored feature definition '{FeatureName}' references missing parent '{ParentName}'; attaching it at the top of group '{GroupName}'"
    )]
    internal static partial void LogOrphanedFeatureDefinition(
        this ILogger logger,
        string featureName,
        string parentName,
        string groupName
    );
}
