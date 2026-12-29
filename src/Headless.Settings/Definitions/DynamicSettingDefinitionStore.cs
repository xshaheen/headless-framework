// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Serialization.Metadata;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Serializer.Modifiers;
using Microsoft.Extensions.Options;
using Nito.AsyncEx;

namespace Headless.Settings;

/// <summary>
/// Default implementation of <see cref="IDynamicSettingDefinitionStore"/> that synchronises setting
/// definitions between a persistent repository and a local in-memory cache, coordinated across
/// application instances via distributed locking and a shared cache stamp.
/// </summary>
internal sealed class DynamicSettingDefinitionStore(
    ISettingDefinitionRecordRepository definitionRepository,
    IStaticSettingDefinitionStore staticStore,
    ISettingDefinitionSerializer definitionSerializer,
    ICache distributedCache,
    IDistributedLock distributedLockProvider,
    IGuidGenerator guidGenerator,
    IHostIdentityAccessor application,
    IOptions<SettingManagementOptions> optionsAccessor,
    IOptions<SettingManagementProvidersOptions> providersAccessor,
    TimeProvider timeProvider
) : IDynamicSettingDefinitionStore, IDisposable
{
    private readonly SettingManagementOptions _options = optionsAccessor.Value;
    private readonly SettingManagementProvidersOptions _providers = providersAccessor.Value;

    /// <summary>
    /// A lock key for the application features update to allow only one instance to try
    /// to save the changes at a time.
    /// </summary>
    private readonly string _appSaveLockKey = $"settings:{application.ApplicationName}_update_lock";

    /// <summary>A hash of the application features to check if there are changes and need to save them.</summary>
    private readonly string _appSaveFeaturesHashCacheKey = $"settings:{application.ApplicationName}_hash";

    #region Get Methods

    /// <inheritdoc/>
    public async Task<SettingDefinition?> GetOrDefaultAsync(string name, CancellationToken cancellationToken = default)
    {
        if (!_options.IsDynamicSettingStoreEnabled)
        {
            return null;
        }

        // Fast path: lock-free read if cache is fresh
        if (!_IsUpdateMemoryCacheRequired())
        {
            return _memoryCache.GetOrDefault(name);
        }

        using (await _syncSemaphore.LockAsync(cancellationToken).ConfigureAwait(false))
        {
            await _EnsureMemoryCacheIsUptoDateAsync(cancellationToken).ConfigureAwait(false);

            return _memoryCache.GetOrDefault(name);
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SettingDefinition>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.IsDynamicSettingStoreEnabled)
        {
            return [];
        }

        // Fast path: lock-free read if cache is fresh
        if (!_IsUpdateMemoryCacheRequired())
        {
            return _settingListCache;
        }

        using (await _syncSemaphore.LockAsync(cancellationToken).ConfigureAwait(false))
        {
            await _EnsureMemoryCacheIsUptoDateAsync(cancellationToken).ConfigureAwait(false);

            return _settingListCache;
        }
    }

    #endregion

    #region Get Helpers

    private const long _NeverCheckedTimestamp = long.MinValue;
    private string? _cacheStamp;
    private long _lastCheckTimestamp = _NeverCheckedTimestamp;
    private readonly SemaphoreSlim _syncSemaphore = new(1, 1);
    private volatile Dictionary<string, SettingDefinition> _memoryCache = [with(StringComparer.Ordinal)];
    private volatile IReadOnlyList<SettingDefinition> _settingListCache = [];

    private async Task _EnsureMemoryCacheIsUptoDateAsync(CancellationToken cancellationToken)
    {
        if (!_IsUpdateMemoryCacheRequired())
        {
            return; // Get the latest setting with a small delay for optimization
        }

        var cacheStamp = await _GetOrSetDistributedCacheStampAsync(cancellationToken).ConfigureAwait(false);

        if (string.Equals(cacheStamp, _cacheStamp, StringComparison.Ordinal))
        {
            Volatile.Write(ref _lastCheckTimestamp, timeProvider.GetTimestamp());

            return;
        }

        await _UpdateInMemoryCacheAsync(cancellationToken).ConfigureAwait(false);
        _cacheStamp = cacheStamp;
        // Release-publish after the cache swaps so lock-free readers observing the fresh timestamp see the new caches.
        Volatile.Write(ref _lastCheckTimestamp, timeProvider.GetTimestamp());
    }

    private async Task<string> _GetOrSetDistributedCacheStampAsync(CancellationToken cancellationToken)
    {
        var cachedStamp = await distributedCache
            .GetAsync<string>(_options.CommonSettingsUpdatedStampCacheKey, cancellationToken)
            .ConfigureAwait(false);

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
                "Could not acquire distributed lock for setting definition common stamp check!"
            ); // This request will fail

        cancellationToken.ThrowIfCancellationRequested();

        cachedStamp = await distributedCache
            .GetAsync<string>(_options.CommonSettingsUpdatedStampCacheKey, cancellationToken)
            .ConfigureAwait(false);

        if (!cachedStamp.IsNull)
        {
            return cachedStamp.Value;
        }

        return await _ChangeCommonStampAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task _UpdateInMemoryCacheAsync(CancellationToken cancellationToken)
    {
        var records = await definitionRepository.GetListAsync(cancellationToken).ConfigureAwait(false);

        var newCache = new Dictionary<string, SettingDefinition>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            newCache[record.Name] = definitionSerializer.Deserialize(record);
        }

        _memoryCache = newCache; // Atomic swap via volatile
        _settingListCache = [.. newCache.Values];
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

    public void Dispose()
    {
        _syncSemaphore.Dispose();
    }

    #endregion

    #region Save Method

    /// <inheritdoc/>
    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await using var applicationDistributedLock = await distributedLockProvider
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

        if (applicationDistributedLock is null)
        {
            return; // Another application instance is already doing it
        }

        cancellationToken.ThrowIfCancellationRequested();
        var cachedHash = await distributedCache
            .GetAsync<string>(_appSaveFeaturesHashCacheKey, cancellationToken)
            .ConfigureAwait(false);
        var records = definitionSerializer.Serialize(
            await staticStore.GetAllAsync(cancellationToken).ConfigureAwait(false)
        );
        var currentHash = _CalculateHash(records, _providers.DeletedSettings);

        if (string.Equals(cachedHash.Value, currentHash, StringComparison.Ordinal))
        {
            return; // No changes
        }

        await using var commonDistributedLock = await distributedLockProvider
            .TryAcquireAsync(
                _options.CrossApplicationsCommonLockKey,
                new DistributedLockAcquireOptions
                {
                    TimeUntilExpires = _options.CrossApplicationsCommonLockExpiration,
                    AcquireTimeout = _options.CrossApplicationsCommonLockAcquireTimeout,
                },
                cancellationToken
            )
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Could not acquire distributed lock for saving static Settings!"); // It will re-try

        var (newRecords, changes, deletedRecords) = await _DiffSettingsAsync(records, cancellationToken)
            .ConfigureAwait(false);
        var changedRecords = changes.ConvertAll(static change =>
        {
            change.Stored.Patch(change.Declared);

            return change.Stored;
        });

        var hasChangesInSettings = newRecords.Count != 0 || changedRecords.Count != 0 || deletedRecords.Count != 0;

        if (hasChangesInSettings)
        {
            await definitionRepository
                .SaveAsync(newRecords, changedRecords, deletedRecords, cancellationToken)
                .ConfigureAwait(false);
        }

        // An earlier attempt may have committed the rows before failing to publish the stamp.
        await _ChangeCommonStampAsync(cancellationToken).ConfigureAwait(false);

        await distributedCache
            .UpsertAsync(
                _appSaveFeaturesHashCacheKey,
                currentHash,
                _options.SettingsHashCacheExpiration,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reports whether the stored records already hold the application's static setting definitions, serialized as
    /// <see cref="SaveAsync"/> serializes them, and none of the configured deleted settings. Reads the records only: it
    /// writes nothing, takes no lock, and ignores the saved hash, so it reports what the store holds.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns><see langword="true"/> when <see cref="SaveAsync"/> would change nothing.</returns>
    internal async Task<bool> HoldsStaticDefinitionsAsync(CancellationToken cancellationToken)
    {
        var records = definitionSerializer.Serialize(
            await staticStore.GetAllAsync(cancellationToken).ConfigureAwait(false)
        );
        var (newRecords, changedRecords, deletedRecords) = await _DiffSettingsAsync(records, cancellationToken)
            .ConfigureAwait(false);

        return newRecords.Count == 0 && changedRecords.Count == 0 && deletedRecords.Count == 0;
    }

    #endregion

    #region Save Helpers

    private readonly JsonSerializerOptions _jsonSerializerOptions = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                JsonPropertiesModifiers<SettingDefinitionRecord>.CreateIgnorePropertyModifyAction(x => x.Id),
            },
        },
    };

    // Compares without patching, so the verify path can share it; SaveAsync patches each changed stored record.
    private async Task<(
        List<SettingDefinitionRecord> NewRecords,
        List<(SettingDefinitionRecord Stored, SettingDefinitionRecord Declared)> ChangedRecords,
        List<SettingDefinitionRecord> DeletedRecords
    )> _DiffSettingsAsync(List<SettingDefinitionRecord> settingRecords, CancellationToken cancellationToken)
    {
        var dbRecords = await definitionRepository.GetListAsync(cancellationToken).ConfigureAwait(false);
        var dbRecordsMap = dbRecords.ToDictionary(x => x.Name, StringComparer.Ordinal);

        var newRecords = new List<SettingDefinitionRecord>();
        var changedRecords = new List<(SettingDefinitionRecord Stored, SettingDefinitionRecord Declared)>();
        var deletedRecords = new List<SettingDefinitionRecord>();
        var declaredSettingNames = new HashSet<string>(StringComparer.Ordinal);

        // Handle new and changed records
        foreach (var record in settingRecords)
        {
            declaredSettingNames.Add(record.Name);
            var dbSettingRecord = dbRecordsMap.GetOrDefault(record.Name);

            if (dbSettingRecord is null)
            {
                newRecords.Add(record); // New

                continue;
            }

            if (record.HasSameData(dbSettingRecord))
            {
                continue; // Not changed
            }

            changedRecords.Add((dbSettingRecord, record)); // Changed
        }

        // Handle deleted records
        if (_providers.DeletedSettings.Count != 0)
        {
            deletedRecords.AddRange(
                dbRecordsMap.Values.Where(x =>
                    _providers.DeletedSettings.Contains(x.Name) && !declaredSettingNames.Contains(x.Name)
                )
            );
        }

        return (newRecords, changedRecords, deletedRecords);
    }

    private string _CalculateHash(List<SettingDefinitionRecord> settingRecords, IEnumerable<string> deletedSettings)
    {
        var stringBuilder = new StringBuilder();

        stringBuilder.Append("SettingRecords:");
        stringBuilder.AppendLine(JsonSerializer.Serialize(settingRecords, _jsonSerializerOptions));

        stringBuilder.Append("DeletedSetting:");
        stringBuilder.Append(
            JsonSerializer.Serialize(deletedSettings.Order(StringComparer.Ordinal), _jsonSerializerOptions)
        );

        return stringBuilder.ToString().ToSha256();
    }

    #endregion

    #region Helpers

    /// <summary>Change the cache stamp to notify other instances to update their local caches</summary>
    private async Task<string> _ChangeCommonStampAsync(CancellationToken cancellationToken)
    {
        var stamp = guidGenerator.Create().ToString("N");

        await distributedCache
            .UpsertAsync(
                _options.CommonSettingsUpdatedStampCacheKey,
                stamp,
                _options.CommonSettingsUpdatedStampCacheExpiration,
                cancellationToken
            )
            .ConfigureAwait(false);

        return stamp;
    }

    #endregion
}

/// <summary>
/// Store for setting definitions that are defined dynamically from an external source such as a database.
/// </summary>
public interface IDynamicSettingDefinitionStore
{
    /// <summary>Returns all setting definitions held in the dynamic store.</summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A read-only list of all known <see cref="SettingDefinition"/> instances.</returns>
    Task<IReadOnlyList<SettingDefinition>> GetAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the setting definition with the given <paramref name="name"/>, or <see langword="null"/> if not found.</summary>
    /// <param name="name">The unique name of the setting definition to look up.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The matching <see cref="SettingDefinition"/>, or <see langword="null"/>.</returns>
    Task<SettingDefinition?> GetOrDefaultAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Persists the current application's static settings to the dynamic store.</summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the distributed lock for the common stamp check or the cross-application save lock cannot be acquired.
    /// </exception>
    Task SaveAsync(CancellationToken cancellationToken = default);
}
