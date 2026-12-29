// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.MultiTenancy;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Permissions;

/// <summary>Rewrites grant cache entries with the status a write stored, once a unit of work commits.</summary>
internal static class PermissionGrantCacheInvalidation
{
    /// <summary>Fills each of <paramref name="cacheItems"/> only where the cache holds no entry yet.</summary>
    /// <returns>How many entries were absent and are now filled.</returns>
    public static async ValueTask<int> FillAbsentAsync(
        ICache<PermissionGrantCacheItem> cache,
        IDictionary<string, PermissionGrantCacheItem> cacheItems,
        TimeSpan expiration,
        CancellationToken cancellationToken
    )
    {
        if (cacheItems.Count == 0)
        {
            return 0;
        }

        return await cache.TryInsertAllAsync(cacheItems, expiration, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings the entries of <paramref name="names"/> for one provider target to what the repository holds now, under
    /// the current tenant. A store write calls it after its commit instead of storing the status it wrote, so two
    /// writers whose cache writes land in the opposite order to their commits still leave the last committed status
    /// cached.
    /// A write passes <see cref="CancellationToken.None"/>: its commit is durable, so a caller that stops waiting must
    /// not leave the cache serving the value the write replaced until the entry expires.
    /// </summary>
    public static ValueTask SyncAsync(
        ICache<PermissionGrantCacheItem> cache,
        IPermissionGrantRepository repository,
        IEnumerable<string> names,
        string providerName,
        string providerKey,
        TimeSpan expiration,
        CancellationToken cancellationToken
    )
    {
        var keyToName = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var name in names)
        {
            keyToName[PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey)] = name;
        }

        return cache.SyncWithSourceAsync(
            keyToName.Keys,
            async (keys, token) =>
            {
                var records = await repository
                    .GetListAsync(
                        keys.Select(key => keyToName[key]).ToHashSet(StringComparer.Ordinal),
                        providerName,
                        providerKey,
                        token
                    )
                    .ConfigureAwait(false);

                var stored = new Dictionary<string, bool>(StringComparer.Ordinal);

                foreach (var record in records)
                {
                    stored[record.Name] = record.IsGranted;
                }

                var items = new Dictionary<string, PermissionGrantCacheItem>(StringComparer.Ordinal);

                foreach (var key in keys)
                {
                    // No row is cached as undefined, not removed, so a reader that loaded the row before it was deleted
                    // cannot fill it back: readers fill only an absent entry.
                    items[key] = new PermissionGrantCacheItem(
                        stored.TryGetValue(keyToName[key], out var isGranted) ? isGranted : null
                    );
                }

                return items;
            },
            expiration,
            cancellationToken
        );
    }

    /// <summary>
    /// Runs <see cref="SyncAsync"/> and, when it fails, removes the entries of <paramref name="names"/> so the next
    /// check loads them from the repository instead of serving the status the write replaced until it expires. Call it
    /// only after the write committed, under the tenant that made it: both faults are logged, not thrown, because the
    /// write is already durable.
    /// </summary>
    /// <remarks>
    /// Removing the entry gives up what a stored entry guarantees: a check already in flight across the commit, which
    /// loaded the rows before it, can fill the old status back, and that fill then lasts until the entry expires. Only
    /// a check that started before the commit and fills after the removal can do this; leaving the entry in place made
    /// the old status certain.
    /// </remarks>
    public static async ValueTask SyncOrRemoveAsync(
        ICache<PermissionGrantCacheItem> cache,
        IPermissionGrantRepository repository,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        TimeSpan expiration,
        ILogger logger
    )
    {
        try
        {
            await SyncAsync(cache, repository, names, providerName, providerKey, expiration, CancellationToken.None)
                .ConfigureAwait(false);

            return;
        }
#pragma warning disable CA1031 // The commit is durable; a cache fault must not turn it into a reported failure.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.LogFailedToInvalidateGrantCache(exception, names.Count);
        }

        await RemoveAsync(cache, names, providerName, providerKey, logger).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <see cref="SyncAsync"/> and, when it fails or is cancelled, removes the entries of <paramref name="names"/>
    /// before rethrowing, so a caller that asked for fresh statuses and sees the failure is not left with the stale ones
    /// until they expire. A failed removal is logged and the sync fault is still the one thrown.
    /// </summary>
    /// <remarks>The fill window described on <see cref="SyncOrRemoveAsync"/> applies here too.</remarks>
    public static async ValueTask SyncOrRemoveThenThrowAsync(
        ICache<PermissionGrantCacheItem> cache,
        IPermissionGrantRepository repository,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        TimeSpan expiration,
        ILogger logger,
        CancellationToken cancellationToken
    )
    {
        try
        {
            await SyncAsync(cache, repository, names, providerName, providerKey, expiration, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await RemoveAsync(cache, names, providerName, providerKey, logger).ConfigureAwait(false);

            throw;
        }
    }

    internal static async ValueTask RemoveAsync(
        ICache<PermissionGrantCacheItem> cache,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        ILogger logger
    )
    {
        try
        {
            // Not the caller's token: a cancelled sync may have swapped some entries, and the rest must still go.
            await cache
                .RemoveAllAsync(
                    names.Select(name => PermissionGrantCacheItem.CalculateCacheKey(name, providerName, providerKey)),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A removal fault must neither fail a durable write nor replace the fault being rethrown.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.LogFailedToRemoveGrantCache(exception, names.Count);
        }
    }

    /// <summary>
    /// Runs <see cref="SyncOrRemoveAsync"/> after <paramref name="unitOfWork" /> commits, under the tenant that made the
    /// write. A rolled-back unit touches nothing, so readers never cache a status the rollback discarded.
    /// </summary>
    public static void SyncAfterCommit(
        IUnitOfWork unitOfWork,
        ICache<PermissionGrantCacheItem> cache,
        IPermissionGrantRepository repository,
        ICurrentTenant currentTenant,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        TimeSpan expiration,
        ILogger logger
    )
    {
        if (names.Count == 0)
        {
            return;
        }

        var tenantId = currentTenant.Id;
        var tenantName = currentTenant.Name;

        unitOfWork.OnCompleted(async () =>
        {
            // The cache and the repository are tenant-scoped through the current tenant, which the code completing the
            // unit may no longer hold.
            using (currentTenant.Change(tenantId, tenantName))
            {
                await SyncOrRemoveAsync(cache, repository, names, providerName, providerKey, expiration, logger)
                    .ConfigureAwait(false);
            }
        });
    }
}

internal static partial class PermissionGrantCacheInvalidationLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToInvalidateGrantCacheAfterCommit",
        Level = LogLevel.Warning,
        Message = "Failed to update {KeyCount} permission grant cache entries after the write committed; removing them so the next check loads them from the store"
    )]
    internal static partial void LogFailedToInvalidateGrantCache(
        this ILogger logger,
        Exception exception,
        int keyCount
    );

    [LoggerMessage(
        EventId = 2,
        EventName = "FailedToRemoveGrantCacheAfterFailedSync",
        Level = LogLevel.Error,
        Message = "Failed to remove {KeyCount} permission grant cache entries after their update failed; they serve the status the committed write replaced until they expire"
    )]
    internal static partial void LogFailedToRemoveGrantCache(this ILogger logger, Exception exception, int keyCount);

    [LoggerMessage(
        EventId = 3,
        EventName = "FailedToCheckGrantCacheAfterDelete",
        Level = LogLevel.Warning,
        Message = "Failed to check the permission grant cache for statuses an earlier delete left behind; "
            + "they are served until they expire or the delete is repeated"
    )]
    internal static partial void LogFailedToCheckGrantCacheAfterDelete(this ILogger logger, Exception exception);
}
