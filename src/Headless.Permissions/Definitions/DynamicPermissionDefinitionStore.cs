// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Text.Json.Serialization.Metadata;
using Headless.Caching;
using Headless.Context;
using Headless.DistributedLocks;
using Headless.Messaging;
using Headless.Serializer.Modifiers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nito.AsyncEx;

namespace Headless.Permissions;

/// <summary>
/// Default implementation of <see cref="IDynamicPermissionDefinitionStore"/> that reads permission definitions
/// from a database via <see cref="IPermissionDefinitionRecordRepository"/> and caches them in memory.
/// The in-memory cache is refreshed lazily when <see cref="PermissionManagementOptions.DynamicDefinitionsMemoryCacheExpiration"/>
/// elapses or when a new cross-application stamp is detected in the distributed cache (the stamp is updated by
/// any application instance that calls <see cref="SaveAsync"/>).
/// Implements <see cref="IDisposable"/> to release the internal semaphore.
/// </summary>
internal sealed class DynamicPermissionDefinitionStore(
    IPermissionDefinitionRecordRepository repository,
    IStaticPermissionDefinitionStore staticStore,
    IPermissionDefinitionSerializer serializer,
    ICache distributedCache,
    IDistributedLock distributedLockProvider,
    IGuidGenerator guidGenerator,
    IHostIdentityAccessor application,
    IOptions<PermissionManagementOptions> optionsAccessor,
    IOptions<PermissionManagementProvidersOptions> providersAccessor,
    TimeProvider timeProvider,
    IBus? messagePublisher = null,
    ILogger<DynamicPermissionDefinitionStore>? logger = null
) : IDynamicPermissionDefinitionStore, IDisposable
{
    private readonly ILogger<DynamicPermissionDefinitionStore> _logger = logger
        ?? NullLogger<DynamicPermissionDefinitionStore>.Instance;

    // A system message: a change made from host scope carries no tenant, and its announcement must still reach peers
    // when the host requires a tenant on every publish.
    private static readonly PublishOptions _ChangedPublishOptions = new() { IsSystemMessage = true };

    private readonly PermissionManagementOptions _options = optionsAccessor.Value;
    private readonly PermissionManagementProvidersOptions _providers = providersAccessor.Value;

    /// <summary>
    /// A lock key for the application permissions update to allow only one instance to try
    /// to save the changes at a time.
    /// </summary>
    private readonly string _appSaveLockKey = $"permissions:{application.ApplicationName}_update_lock";

    /// <summary>
    /// The names a save committed and has not announced. A failed announcement fails the save, and the retry finds the
    /// rows already stored, so only this set still knows what to announce. Replaced under the application's save lock, and
    /// immutable because a caller that cannot get that lock reads it too.
    /// </summary>
    private ImmutableHashSet<string> _unannouncedPermissions = ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    /// <summary>A hash of the application permissions to check if there are changes and need to save them.</summary>
    private readonly string _appSavePermissionsHashCacheKey = $"permissions:{application.ApplicationName}_hash";

    #region Get Methods

    public async Task<PermissionDefinition?> GetOrDefaultAsync(
        string name,
        CancellationToken cancellationToken = default
    )
    {
        if (!_options.IsDynamicPermissionStoreEnabled)
        {
            return null;
        }

        // Fast path: lock-free read if cache is fresh
        if (!_IsUpdateMemoryCacheRequired())
        {
            return _permissionMemoryCache.GetOrDefault(name);
        }

        using (await _syncSemaphore.LockAsync(cancellationToken).ConfigureAwait(false))
        {
            await _EnsureMemoryCacheIsUptoDateAsync(cancellationToken).ConfigureAwait(false);
            return _permissionMemoryCache.GetOrDefault(name);
        }
    }

    public async Task<IReadOnlyList<PermissionDefinition>> GetPermissionsAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (!_options.IsDynamicPermissionStoreEnabled)
        {
            return [];
        }

        // Fast path: lock-free read if cache is fresh
        if (!_IsUpdateMemoryCacheRequired())
        {
            return _permissionListCache;
        }

        using (await _syncSemaphore.LockAsync(cancellationToken).ConfigureAwait(false))
        {
            await _EnsureMemoryCacheIsUptoDateAsync(cancellationToken).ConfigureAwait(false);
            return _permissionListCache;
        }
    }

    public async Task<IReadOnlyList<PermissionGroupDefinition>> GetGroupsAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (!_options.IsDynamicPermissionStoreEnabled)
        {
            return [];
        }

        // Fast path: lock-free read if cache is fresh
        if (!_IsUpdateMemoryCacheRequired())
        {
            return _groupListCache;
        }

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
    private volatile Dictionary<string, PermissionGroupDefinition> _groupMemoryCache = [with(StringComparer.Ordinal)];
    private volatile Dictionary<string, PermissionDefinition> _permissionMemoryCache = [with(StringComparer.Ordinal)];
    private volatile IReadOnlyList<PermissionGroupDefinition> _groupListCache = [];
    private volatile IReadOnlyList<PermissionDefinition> _permissionListCache = [];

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
        var cacheKey = _options.CommonPermissionsUpdatedStampCacheKey;
        var cachedStamp = await distributedCache.GetAsync<string>(cacheKey, cancellationToken).ConfigureAwait(false);

        if (!cachedStamp.IsNull)
        {
            return cachedStamp.Value;
        }

        await using var commonLockHandle = await distributedLockProvider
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
                "Could not acquire distributed lock for permission definition common stamp check!"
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
        var permissionGroupRecords = await repository.GetGroupsListAsync(cancellationToken).ConfigureAwait(false);
        var permissionRecords = await repository.GetPermissionsListAsync(cancellationToken).ConfigureAwait(false);

        var newGroupCache = new Dictionary<string, PermissionGroupDefinition>(StringComparer.Ordinal);
        var newPermissionCache = new Dictionary<string, PermissionDefinition>(StringComparer.Ordinal);

        var context = new PermissionDefinitionContext();

        // Pre-group once: the per-group scans and the recursive per-record ParentName scans over the full
        // record list are O(records²) for large permission sets. Lookups preserve source order per key.
        var permissionsByGroup = permissionRecords.ToLookup(p => p.GroupName, StringComparer.Ordinal);
        var permissionsByParent = permissionRecords
            .Where(p => p.ParentName is not null)
            .ToLookup(p => p.ParentName!, StringComparer.Ordinal);
        var storedPermissionNames = permissionRecords.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var permissionGroupRecord in permissionGroupRecords)
        {
            var permissionGroup = context.AddGroup(permissionGroupRecord.Name, permissionGroupRecord.DisplayName);

            newGroupCache[permissionGroup.Name] = permissionGroup;

            foreach (var property in permissionGroupRecord.ExtraProperties)
            {
                permissionGroup[property.Key] = property.Value;
            }

            foreach (var permissionRecord in permissionsByGroup[permissionGroup.Name])
            {
                if (permissionRecord.ParentName is null)
                {
                    _UpdateInMemoryStoreCacheAddFeatureRecursively(
                        permissionGroup,
                        permissionRecord,
                        permissionsByParent,
                        newPermissionCache
                    );
                }
                else if (!storedPermissionNames.Contains(permissionRecord.ParentName))
                {
                    _logger.LogOrphanedPermissionDefinition(
                        permissionRecord.Name,
                        permissionRecord.ParentName,
                        permissionGroup.Name
                    );

                    _UpdateInMemoryStoreCacheAddFeatureRecursively(
                        permissionGroup,
                        permissionRecord,
                        permissionsByParent,
                        newPermissionCache
                    );
                }
            }
        }

        _groupMemoryCache = newGroupCache;
        _permissionMemoryCache = newPermissionCache;
        _groupListCache = [.. newGroupCache.Values];
        _permissionListCache = [.. newPermissionCache.Values];
    }

    private static void _UpdateInMemoryStoreCacheAddFeatureRecursively(
        ICanAddChildPermission permissionContainer,
        PermissionDefinitionRecord permissionRecord,
        ILookup<string, PermissionDefinitionRecord> permissionsByParent,
        Dictionary<string, PermissionDefinition> permissionCache
    )
    {
        var permission = permissionContainer.AddChild(
            Permission.FromRuntimeName(permissionRecord.Name),
            permissionRecord.DisplayName,
            permissionRecord.IsEnabled
        );

        permissionCache[permission.Name] = permission;

        permission.IsSecurityCritical = permissionRecord.IsSecurityCritical;

        if (!permissionRecord.Providers.IsNullOrWhiteSpace())
        {
            permission.Providers.AddRange(permissionRecord.Providers.Split(','));
        }

        var dependsOn = PermissionDefinitionSerializer.DeserializeDependsOn(permissionRecord.DependsOn);

        if (dependsOn.Length != 0)
        {
            permission.AddDependencies([.. dependsOn.Select(Permission.FromRuntimeName)]);
        }

        foreach (var property in permissionRecord.ExtraProperties)
        {
            permission[property.Key] = property.Value;
        }

        foreach (var subPermission in permissionsByParent[permissionRecord.Name])
        {
            _UpdateInMemoryStoreCacheAddFeatureRecursively(
                permission,
                subPermission,
                permissionsByParent,
                permissionCache
            );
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

    public void Dispose()
    {
        _syncSemaphore.Dispose();
    }

    #endregion

    #region Save Methods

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
            if (_unannouncedPermissions.Count != 0)
            {
                // The instance that holds the lock finds these rows stored and announces nothing, so this one retries.
                throw new InvalidOperationException(
                    "Could not acquire the application's save lock to announce the saved permissions."
                );
            }

            return; // Another application instance is already doing it
        }

        cancellationToken.ThrowIfCancellationRequested();

        // NOTE: This can be further optimized by using 4 cache values for:
        // Groups, features, deleted groups and deleted features.
        // But the code would be more complex.
        // This is enough for now.

        var cachedHash = await distributedCache
            .GetAsync<string>(_appSavePermissionsHashCacheKey, cancellationToken)
            .ConfigureAwait(false);
        var groups = await staticStore.GetGroupsAsync(cancellationToken).ConfigureAwait(false);
        var (permissionGroupRecords, permissionRecords) = serializer.Serialize(groups);

        var currentHash = _CalculateHash(
            permissionGroupRecords,
            permissionRecords,
            _providers.DeletedPermissionGroups,
            _providers.DeletedPermissions
        );

        // Another instance can store the hash between this instance's failed announcement and its retry.
        if (
            string.Equals(cachedHash.Value, currentHash, StringComparison.Ordinal)
            && _unannouncedPermissions.Count == 0
        )
        {
            return; // No changes
        }

        await using var commonLockHandle = await distributedLockProvider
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
            ?? throw new InvalidOperationException("Could not acquire distributed lock for saving static permissions!"); // It will re-try

        var (newGroups, changedGroups, deletedGroups) = await _DiffPermissionGroupsAsync(
                permissionGroupRecords,
                cancellationToken
            )
            .ConfigureAwait(false);

        var (newPermissions, changedPermissions, deletedPermissions) = await _DiffPermissionsAsync(
                permissionRecords,
                cancellationToken
            )
            .ConfigureAwait(false);

        var updatedGroups = changedGroups.ConvertAll(static change =>
        {
            change.Stored.Patch(change.Declared);

            return change.Stored;
        });
        var updatedPermissions = changedPermissions.ConvertAll(static change =>
        {
            change.Stored.Patch(change.Declared);

            return change.Stored;
        });

        var hasChangesInGroups = newGroups.Count != 0 || updatedGroups.Count != 0 || deletedGroups.Count != 0;
        var hasChangesInPermissions =
            newPermissions.Count != 0 || updatedPermissions.Count != 0 || deletedPermissions.Count != 0;

        if (hasChangesInGroups || hasChangesInPermissions)
        {
            await repository
                .SaveAsync(
                    newGroups,
                    updatedGroups,
                    deletedGroups,
                    newPermissions,
                    updatedPermissions,
                    deletedPermissions,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // Messaging is optional for Permissions, as it is for PermissionManager: without a bus, the common stamp changed
        // below is how other instances learn of the change, at their next refresh.
        if (messagePublisher is not null)
        {
            _unannouncedPermissions = _unannouncedPermissions
                .Union(newPermissions.Select(static x => x.Name))
                .Union(updatedPermissions.Select(static x => x.Name));
        }

        // An earlier attempt may have committed the rows before failing to publish the stamp.
        await _ChangeCommonStampAsync(cancellationToken).ConfigureAwait(false);

        if (messagePublisher is not null && _unannouncedPermissions.Count != 0)
        {
            var message = new DynamicPermissionDefinitionsChanged
            {
                UniqueId = guidGenerator.Create().ToString(),
                Permissions = [.. _unannouncedPermissions],
            };

            await messagePublisher
                .PublishAsync(PermissionTopics.DefinitionsChanged, message, _ChangedPublishOptions, cancellationToken)
                .ConfigureAwait(false);

            _unannouncedPermissions = _unannouncedPermissions.Clear();
        }

        await distributedCache
            .UpsertAsync(
                _appSavePermissionsHashCacheKey,
                currentHash,
                _options.PermissionsHashCacheExpiration,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Reports whether the stored records already hold the application's static permission definitions, serialized as
    /// <see cref="SaveAsync"/> serializes them, and none of the configured deleted groups or permissions. Reads the
    /// records only: it writes nothing, takes no lock, and ignores the saved hash, so it reports what the store holds.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><see langword="true"/> when <see cref="SaveAsync"/> would change nothing.</returns>
    internal async Task<bool> HoldsStaticDefinitionsAsync(CancellationToken cancellationToken)
    {
        var groups = await staticStore.GetGroupsAsync(cancellationToken).ConfigureAwait(false);
        var (permissionGroupRecords, permissionRecords) = serializer.Serialize(groups);

        var (newGroups, changedGroups, deletedGroups) = await _DiffPermissionGroupsAsync(
                permissionGroupRecords,
                cancellationToken
            )
            .ConfigureAwait(false);

        var (newPermissions, changedPermissions, deletedPermissions) = await _DiffPermissionsAsync(
                permissionRecords,
                cancellationToken
            )
            .ConfigureAwait(false);

        return newGroups.Count == 0
            && changedGroups.Count == 0
            && deletedGroups.Count == 0
            && newPermissions.Count == 0
            && changedPermissions.Count == 0
            && deletedPermissions.Count == 0;
    }

    #endregion

    #region Save Helpers

    // Compares without patching, so the verify path can share it; SaveAsync patches each changed stored record.
    private async Task<(
        List<PermissionGroupDefinitionRecord> NewRecords,
        List<(PermissionGroupDefinitionRecord Stored, PermissionGroupDefinitionRecord Declared)> ChangedRecords,
        List<PermissionGroupDefinitionRecord> DeletedRecords
    )> _DiffPermissionGroupsAsync(
        IEnumerable<PermissionGroupDefinitionRecord> permissionGroupRecords,
        CancellationToken cancellationToken
    )
    {
        var dbRecords = await repository.GetGroupsListAsync(cancellationToken).ConfigureAwait(false);
        var dbRecordsMap = dbRecords.ToDictionary(x => x.Name, StringComparer.Ordinal);

        var newRecords = new List<PermissionGroupDefinitionRecord>();
        var changedRecords =
            new List<(PermissionGroupDefinitionRecord Stored, PermissionGroupDefinitionRecord Declared)>();
        var deletedRecords = new List<PermissionGroupDefinitionRecord>();
        var declaredGroupNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var permissionGroupRecord in permissionGroupRecords)
        {
            declaredGroupNames.Add(permissionGroupRecord.Name);
            var dbRecord = dbRecordsMap.GetOrDefault(permissionGroupRecord.Name);

            if (dbRecord is null) // New
            {
                newRecords.Add(permissionGroupRecord);

                continue;
            }

            if (permissionGroupRecord.HasSameData(dbRecord)) // Not changed
            {
                continue;
            }

            changedRecords.Add((dbRecord, permissionGroupRecord)); // Changed
        }

        // Handle deleted records
        if (_providers.DeletedPermissionGroups.Count != 0)
        {
            deletedRecords.AddRange(
                dbRecords.Where(x =>
                    _providers.DeletedPermissionGroups.Contains(x.Name) && !declaredGroupNames.Contains(x.Name)
                )
            );
        }

        return (newRecords, changedRecords, deletedRecords);
    }

    private static string _CalculateHash(
        IReadOnlyCollection<PermissionGroupDefinitionRecord> permissionGroupRecords,
        IReadOnlyCollection<PermissionDefinitionRecord> permissionRecords,
        IReadOnlyCollection<string> deletedPermissionGroups,
        IReadOnlyCollection<string> deletedPermissions
    )
    {
        var stringBuilder = new StringBuilder();

        stringBuilder.Append("PermissionGroupRecords:");
        stringBuilder.AppendLine(JsonSerializer.Serialize(permissionGroupRecords, _JsonSerializerOptions));

        stringBuilder.Append("PermissionRecords:");
        stringBuilder.AppendLine(JsonSerializer.Serialize(permissionRecords, _JsonSerializerOptions));

        stringBuilder.Append("DeletedPermissionGroups:");
        stringBuilder.AppendLine(
            JsonSerializer.Serialize(deletedPermissionGroups.Order(StringComparer.Ordinal), _JsonSerializerOptions)
        );

        stringBuilder.Append("DeletedPermission:");
        stringBuilder.Append(
            JsonSerializer.Serialize(deletedPermissions.Order(StringComparer.Ordinal), _JsonSerializerOptions)
        );

        return stringBuilder.ToString().ToSha256();
    }

    private async Task<(
        List<PermissionDefinitionRecord> NewRecords,
        List<(PermissionDefinitionRecord Stored, PermissionDefinitionRecord Declared)> ChangedRecords,
        List<PermissionDefinitionRecord> DeletedRecords
    )> _DiffPermissionsAsync(
        IEnumerable<PermissionDefinitionRecord> permissionRecords,
        CancellationToken cancellationToken = default
    )
    {
        var newRecords = new List<PermissionDefinitionRecord>();
        var changedRecords = new List<(PermissionDefinitionRecord Stored, PermissionDefinitionRecord Declared)>();
        var deletedRecords = new List<PermissionDefinitionRecord>();
        var declaredPermissionNames = new HashSet<string>(StringComparer.Ordinal);

        var dbRecords = await repository.GetPermissionsListAsync(cancellationToken).ConfigureAwait(false);
        var dbRecordsMap = dbRecords.ToDictionary(x => x.Name, StringComparer.Ordinal);

        // Handle new and changed records
        foreach (var permissionRecord in permissionRecords)
        {
            declaredPermissionNames.Add(permissionRecord.Name);
            var dbRecord = dbRecordsMap.GetOrDefault(permissionRecord.Name);

            if (dbRecord is null) // New
            {
                newRecords.Add(permissionRecord);

                continue;
            }

            if (permissionRecord.HasSameData(dbRecord)) // Not changed
            {
                continue;
            }

            changedRecords.Add((dbRecord, permissionRecord)); // Changed
        }

        // Handle deleted records
        if (_providers.DeletedPermissions.Count != 0)
        {
            deletedRecords.AddRange(
                dbRecordsMap.Values.Where(x =>
                    _providers.DeletedPermissions.Contains(x.Name) && !declaredPermissionNames.Contains(x.Name)
                )
            );
        }

        if (_providers.DeletedPermissionGroups.Count != 0)
        {
            deletedRecords.AddIfNotContains(
                dbRecordsMap.Values.Where(x =>
                    _providers.DeletedPermissionGroups.Contains(x.GroupName)
                    && !declaredPermissionNames.Contains(x.Name)
                )
            );
        }

        return (newRecords, changedRecords, deletedRecords);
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
                    JsonPropertiesModifiers<PermissionGroupDefinitionRecord>.CreateIgnorePropertyModifyAction(x =>
                        x.Id
                    ),
                    JsonPropertiesModifiers<PermissionDefinitionRecord>.CreateIgnorePropertyModifyAction(x => x.Id),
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
                _options.CommonPermissionsUpdatedStampCacheKey,
                stamp,
                _options.CommonPermissionsUpdatedStampCacheExpiration,
                cancellationToken
            )
            .ConfigureAwait(false);

        return stamp;
    }

    #endregion
}

/// <summary>
/// DB-backed store for permission definitions that are managed at runtime rather than compiled into code.
/// All read methods return empty/null when <see cref="PermissionManagementOptions.IsDynamicPermissionStoreEnabled"/>
/// is <see langword="false"/>.
/// </summary>
public interface IDynamicPermissionDefinitionStore
{
    /// <summary>Finds a single permission definition by name, or <see langword="null"/> if it does not exist or
    /// the dynamic store is disabled.</summary>
    Task<PermissionDefinition?> GetOrDefaultAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Returns all dynamically-defined permissions, or an empty list when the dynamic store is disabled.</summary>
    Task<IReadOnlyList<PermissionDefinition>> GetPermissionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns all dynamically-defined permission groups, or an empty list when the dynamic store is disabled.</summary>
    Task<IReadOnlyList<PermissionGroupDefinition>> GetGroupsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the current application's static permission definitions to the database so that other application
    /// instances can read them via the dynamic store. Uses a distributed lock scoped to this application name to
    /// prevent concurrent writes; if another instance holds the lock, the call returns without doing work.
    /// Computes a SHA-256 hash of the serialized definitions and skips the write if nothing has changed since the last
    /// save. When groups or permissions change, publishes a <see cref="DynamicPermissionDefinitionsChanged"/> event
    /// and updates the cross-application distributed-cache stamp so other instances invalidate their in-memory caches.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when the cross-application common distributed lock cannot
    /// be acquired during the write phase.</exception>
    Task SaveAsync(CancellationToken cancellationToken = default);
}

internal static partial class DynamicPermissionDefinitionStoreLog
{
    [LoggerMessage(
        EventId = 13,
        EventName = "OrphanedPermissionDefinition",
        Level = LogLevel.Warning,
        Message = "Stored permission definition '{PermissionName}' references missing parent '{ParentName}'; attaching it at the top of group '{GroupName}'"
    )]
    internal static partial void LogOrphanedPermissionDefinition(
        this ILogger logger,
        string permissionName,
        string parentName,
        string groupName
    );
}
