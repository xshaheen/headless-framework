// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Settings;

/// <summary>
/// Keeps a reader's cache fill from overwriting a concurrent write, and writes an enlisted write's values once its unit
/// of work commits.
/// </summary>
/// <remarks>
/// A reader that misses the cache loads the whole provider scope from the repository, then fills the cache. A write that
/// lands between that load and the fill would otherwise be overwritten by the value the reader loaded before it, and
/// stay stale until the entry expires. So a reader fills only entries that are still absent, and every write stores a
/// value (a delete stores an empty item) instead of removing the entry: an entry present at fill time was written by a
/// writer at least as new as the reader's load. A store write stores what the repository holds after its commit, swapped
/// in only while the entry still holds what it read (<see cref="SyncAsync"/>), so writers whose cache writes land out of
/// commit order still leave the last committed value.
/// </remarks>
internal static class SettingValueCacheInvalidation
{
    /// <summary>Fills each of <paramref name="cacheItems"/> only where the cache holds no entry yet.</summary>
    /// <returns>How many entries were absent and are now filled.</returns>
    public static async ValueTask<int> FillAbsentAsync(
        ICache<SettingValueCacheItem> cache,
        IDictionary<string, SettingValueCacheItem> cacheItems,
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
    /// Brings the entries of <paramref name="names"/> under one provider scope to what the repository holds now. A store
    /// write calls it after its commit instead of storing the value it wrote, so two writers whose cache writes land in
    /// the opposite order to their commits still leave the last committed value cached.
    /// A write passes <see cref="CancellationToken.None"/>: its commit is durable, so a caller that stops waiting must
    /// not leave the cache serving the value the write replaced until the entry expires.
    /// </summary>
    public static ValueTask SyncAsync(
        ICache<SettingValueCacheItem> cache,
        ISettingValueRecordRepository repository,
        IEnumerable<string> names,
        string providerName,
        string? providerKey,
        TimeSpan expiration,
        CancellationToken cancellationToken
    )
    {
        var keyToName = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var name in names)
        {
            keyToName[SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey)] = name;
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

                var stored = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (var record in records)
                {
                    stored[record.Name] = record.Value;
                }

                var items = new Dictionary<string, SettingValueCacheItem>(StringComparer.Ordinal);

                foreach (var key in keys)
                {
                    // No row is cached as an empty item, not removed, so a reader that loaded the row before it was
                    // deleted cannot fill it back: readers fill only an absent entry.
                    items[key] = new SettingValueCacheItem(stored.GetValueOrDefault(keyToName[key]));
                }

                return items;
            },
            expiration,
            cancellationToken
        );
    }

    /// <summary>
    /// Runs <see cref="SyncAsync"/> and, when it fails, removes the entries of <paramref name="names"/> so the next read
    /// loads them from the repository instead of serving the value the write replaced until it expires. Call it only
    /// after the write committed: both faults are logged, not thrown, because the write is already durable.
    /// </summary>
    /// <remarks>
    /// Removing the entry gives up what a stored entry guarantees: a read already in flight across the commit, which
    /// loaded the rows before it, can fill the old value back, and that fill then lasts until the entry expires. Only
    /// a read that started before the commit and fills after the removal can do this; leaving the entry in place made
    /// the old value certain.
    /// </remarks>
    public static async ValueTask SyncOrRemoveAsync(
        ICache<SettingValueCacheItem> cache,
        ISettingValueRecordRepository repository,
        IReadOnlyCollection<string> names,
        string providerName,
        string? providerKey,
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
            logger.LogFailedToInvalidateSettingCache(exception, names.Count);
        }

        await _RemoveAsync(cache, names, providerName, providerKey, logger).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <see cref="SyncAsync"/> and, when it fails, removes the entries of <paramref name="names"/> before rethrowing
    /// the fault, so a caller that sees the failure does not also leave the value the write replaced cached until it
    /// expires. A failed removal is logged and the sync fault is still the one thrown.
    /// </summary>
    /// <remarks>The fill window described on <see cref="SyncOrRemoveAsync"/> applies here too.</remarks>
    public static async ValueTask SyncOrRemoveThenThrowAsync(
        ICache<SettingValueCacheItem> cache,
        ISettingValueRecordRepository repository,
        IReadOnlyCollection<string> names,
        string providerName,
        string? providerKey,
        TimeSpan expiration,
        ILogger logger
    )
    {
        try
        {
            await SyncAsync(cache, repository, names, providerName, providerKey, expiration, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            await _RemoveAsync(cache, names, providerName, providerKey, logger).ConfigureAwait(false);

            throw;
        }
    }

    private static async ValueTask _RemoveAsync(
        ICache<SettingValueCacheItem> cache,
        IReadOnlyCollection<string> names,
        string providerName,
        string? providerKey,
        ILogger logger
    )
    {
        try
        {
            await cache
                .RemoveAllAsync(
                    names.Select(name => SettingValueCacheItem.CalculateCacheKey(name, providerName, providerKey)),
                    CancellationToken.None
                )
                .ConfigureAwait(false);
        }
#pragma warning disable CA1031 // A removal fault must neither fail a durable write nor replace the fault being rethrown.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.LogFailedToRemoveSettingCache(exception, names.Count);
        }
    }

    /// <summary>
    /// Runs <see cref="SyncOrRemoveAsync"/> after <paramref name="unitOfWork" /> commits. A rolled-back unit touches
    /// nothing, so readers never cache a value the rollback discarded.
    /// </summary>
    public static void SyncAfterCommit(
        IUnitOfWork unitOfWork,
        ICache<SettingValueCacheItem> cache,
        ISettingValueRecordRepository repository,
        IReadOnlyCollection<string> names,
        string providerName,
        string? providerKey,
        TimeSpan expiration,
        ILogger logger
    )
    {
        if (names.Count == 0)
        {
            return;
        }

        unitOfWork.OnCompleted(() =>
            SyncOrRemoveAsync(cache, repository, names, providerName, providerKey, expiration, logger)
        );
    }
}

internal static partial class SettingValueCacheInvalidationLog
{
    [LoggerMessage(
        EventId = 1,
        EventName = "FailedToInvalidateSettingCacheAfterCommit",
        Level = LogLevel.Warning,
        Message = "Failed to update {KeyCount} setting value cache entries after the write committed; removing them so the next read loads them from the store"
    )]
    internal static partial void LogFailedToInvalidateSettingCache(
        this ILogger logger,
        Exception exception,
        int keyCount
    );

    [LoggerMessage(
        EventId = 2,
        EventName = "FailedToRemoveSettingCacheAfterFailedSync",
        Level = LogLevel.Error,
        Message = "Failed to remove {KeyCount} setting value cache entries after their update failed; they serve the value the committed write replaced until they expire"
    )]
    internal static partial void LogFailedToRemoveSettingCache(this ILogger logger, Exception exception, int keyCount);

    [LoggerMessage(
        EventId = 3,
        EventName = "FailedToCheckSettingCacheAfterDelete",
        Level = LogLevel.Warning,
        Message = "Failed to check the setting value cache for values an earlier delete left behind; "
            + "they are served until they expire or the delete is repeated"
    )]
    internal static partial void LogFailedToCheckSettingCacheAfterDelete(this ILogger logger, Exception exception);
}
