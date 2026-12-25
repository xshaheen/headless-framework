// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.ExceptionServices;
using Headless.Caching;
using Headless.Checks;
using Headless.EntityFramework.Internal;
using Headless.Settings.Internal;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Settings;

/// <summary>
/// EF Core implementation of <see cref="ISettingValueRecordRepository"/> that stores
/// <see cref="SettingValueRecord"/> entities via a pooled <typeparamref name="TContext"/>.
/// </summary>
/// <typeparam name="TContext">The <see cref="DbContext"/> type registered with the DI container.</typeparam>
/// <param name="dbFactory">Factory used to create <typeparamref name="TContext"/> instances per operation.</param>
/// <param name="cache">
/// The setting-value cache shared with <c>SettingValueStore</c>. A write here syncs the current value into the affected
/// cache entry (an empty item for a delete), so a direct repository write (bypassing <c>ISettingManager</c>) is
/// reflected on the next read and a concurrent reader's older load cannot overwrite it.
/// </param>
/// <param name="options">Supplies the cache entry lifetime the value store uses.</param>
internal sealed class EfSettingValueRecordRepository<TContext>(
    IDbContextFactory<TContext> dbFactory,
    ICache<SettingValueCacheItem> cache,
    IOptions<SettingManagementOptions> options,
    ILogger<EfSettingValueRecordRepository<TContext>> logger
) : ISettingValueRecordRepository, ISettingValueRepositoryForStore
    where TContext : DbContext
{
    private const string _ReplayPreventedReason =
        "A setting write joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (BeginAsync or RunAsync) to keep the save replayable.";

    private const string _VersionConflictMessage = "The setting values changed after the version was read.";

    private const string _Owner = "the EF Core settings storage";
    private const string _Operation = "setting value";

    private readonly TimeSpan _cacheExpiration = options.Value.ValueCacheExpiration;
    private readonly IOptions<SettingManagementOptions> _options = options;
    private bool WritesCache { get; init; } = true;

    ISettingValueRecordRepository ISettingValueRepositoryForStore.ForStore(ICache<SettingValueCacheItem> storeCache)
    {
        return ReferenceEquals(storeCache, cache)
            ? new EfSettingValueRecordRepository<TContext>(dbFactory, cache, _options, logger) { WritesCache = false }
            : this;
    }

    /// <inheritdoc/>
    public async Task<SettingValueRecord?> FindAsync(
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        return await db.RunStatementAsync(
                ct =>
                    db.Set<SettingValueRecord>()
                        .AsNoTracking()
                        .OrderBy(x => x.Id)
                        .FirstOrDefaultAsync(
                            s => s.Name == name && s.ProviderName == providerName && s.ProviderKey == providerKey,
                            ct
                        ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<List<SettingValueRecord>> FindAllAsync(
        string name,
        string? providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var query = db.Set<SettingValueRecord>().AsNoTracking().Where(s => s.Name == name);

        if (providerName != null)
        {
            query = query.Where(s => s.ProviderName == providerName);
        }

        if (providerKey != null)
        {
            query = query.Where(s => s.ProviderKey == providerKey);
        }

        return await db.RunStatementAsync(ct => query.ToListAsync(ct), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<List<SettingValueRecord>> GetListAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.RunStatementAsync(
                ct =>
                    db.Set<SettingValueRecord>()
                        .AsNoTracking()
                        .Where(s =>
                            names.Contains(s.Name) && s.ProviderName == providerName && s.ProviderKey == providerKey
                        )
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<List<SettingValueRecord>> GetListAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        return await db.RunStatementAsync(
                ct =>
                    db.Set<SettingValueRecord>()
                        .AsNoTracking()
                        .Where(s => s.ProviderName == providerName && s.ProviderKey == providerKey)
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task InsertAsync(SettingValueRecord setting, CancellationToken cancellationToken = default)
    {
        await dbFactory
            .SaveStoreChangesAsync(
                (db, ct) =>
                {
                    db.Set<SettingValueRecord>().Add(setting);
                    return db.SaveChangesAsync(ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        await _WriteCacheAsync([setting], []).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(SettingValueRecord setting, CancellationToken cancellationToken = default)
    {
        await dbFactory
            .SaveStoreChangesAsync(
                (db, ct) =>
                {
                    db.Set<SettingValueRecord>().Update(setting);
                    return db.SaveChangesAsync(ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        await _WriteCacheAsync([setting], []).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(
        IReadOnlyCollection<SettingValueRecord> settings,
        CancellationToken cancellationToken = default
    )
    {
        await dbFactory
            .SaveStoreChangesAsync(
                (db, ct) =>
                {
                    db.Set<SettingValueRecord>().RemoveRange(settings);
                    return db.SaveChangesAsync(ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        await _WriteCacheAsync([], settings).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task SaveAsync(
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        if (inserted.Count == 0 && updated.Count == 0 && deleted.Count == 0)
        {
            return;
        }

        await dbFactory
            .SaveStoreChangesAsync(
                (db, ct) =>
                {
                    var set = db.Set<SettingValueRecord>();
                    set.AddRange(inserted);
                    set.UpdateRange(updated);
                    set.RemoveRange(deleted);

                    // One SaveChanges runs every statement in the transaction EF opens for it, so a failing row rolls back
                    // the whole batch.
                    return db.SaveChangesAsync(ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
        await _WriteCacheAsync([.. inserted, .. updated], deleted).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<string> SaveIfVersionAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        string expectedVersion,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(names);
        Argument.IsNotNull(expectedVersion);

        await using var strategyContext = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var strategy = strategyContext.Database.CreateExecutionStrategy();

        var committedVersion = await RelationalVersionedWrite
            .ExecuteAsync(
                async (attempt, token) =>
                {
                    // The strategy returns every fault as a value, so it never replays an attempt whose commit reply
                    // was lost; the shared write settles that outcome instead.
                    var outcome = await strategy
                        .ExecuteAsync(
                            async ct =>
                            {
                                try
                                {
                                    await using var db = await dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
                                    await using var transaction = await db
                                        .Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
                                        .ConfigureAwait(false);

                                    // An unchanged save writes nothing, so it holds nothing either.
                                    var result = await _SaveGroupAsync(
                                            db,
                                            names,
                                            providerName,
                                            providerKey,
                                            expectedVersion,
                                            inserted,
                                            updated,
                                            deleted,
                                            holdGroup: inserted.Count != 0 || updated.Count != 0 || deleted.Count != 0,
                                            ct
                                        )
                                        .ConfigureAwait(false);
                                    attempt.BeginCommit(result);
                                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                                    return (Version: result, Error: (ExceptionDispatchInfo?)null);
                                }
#pragma warning disable CA1031 // Returned to the shared write, which settles or rethrows it outside the strategy.
                                catch (Exception exception)
#pragma warning restore CA1031
                                {
                                    return (Version: string.Empty, Error: ExceptionDispatchInfo.Capture(exception));
                                }
                            },
                            token
                        )
                        .ConfigureAwait(false);

                    outcome.Error?.Throw();

                    return outcome.Version;
                },
                async ct =>
                    SettingValueVersion.Compute(
                        providerName,
                        providerKey,
                        names,
                        await GetListAsync(names, providerName, providerKey, ct).ConfigureAwait(false)
                    ),
                expectedVersion,
                _VersionConflictMessage,
                cancellationToken
            )
            .ConfigureAwait(false);

        // The write committed, so a cache fault is logged and its entries removed, never reported as a failed save.
        await _WriteCacheAsync([.. inserted, .. updated], deleted).ConfigureAwait(false);

        return committedVersion;
    }

    public Task<List<SettingValueRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return EntityFrameworkEnlistment.RunAsync(
            dbFactory,
            unitOfWork,
            _Owner,
            _Operation,
            (db, ct) =>
                db.Set<SettingValueRecord>()
                    .AsNoTracking()
                    .Where(s =>
                        names.Contains(s.Name) && s.ProviderName == providerName && s.ProviderKey == providerKey
                    )
                    .ToListAsync(ct),
            cancellationToken
        );
    }

    public Task<List<SettingValueRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return EntityFrameworkEnlistment.RunAsync(
            dbFactory,
            unitOfWork,
            _Owner,
            _Operation,
            (db, ct) =>
                db.Set<SettingValueRecord>()
                    .AsNoTracking()
                    .Where(s => s.ProviderName == providerName && s.ProviderKey == providerKey)
                    .ToListAsync(ct),
            cancellationToken
        );
    }

    public async Task SaveEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken
    )
    {
        if (inserted.Count == 0 && updated.Count == 0 && deleted.Count == 0)
        {
            return;
        }

        await EntityFrameworkEnlistment
            .RunAsync(
                dbFactory,
                unitOfWork,
                _Owner,
                _Operation,
                (db, ct) =>
                {
                    // The enlisted context is not the owner's, so an observed unit's owner (the EF save pipeline)
                    // cannot restore this write on replay; only an owned unit re-runs the caller's block.
                    if (unitOfWork.Resource is { IsOwned: false })
                    {
                        unitOfWork.PreventRetry(_ReplayPreventedReason);
                    }

                    var set = db.Set<SettingValueRecord>();
                    set.AddRange(inserted);
                    set.UpdateRange(updated);
                    set.RemoveRange(deleted);

                    return db.SaveChangesAsync(ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _SyncCacheAfterCommit(unitOfWork, inserted.Concat(updated).Concat(deleted));
    }

    public async Task<string> SaveIfVersionEnlistedAsync(
        IUnitOfWork unitOfWork,
        HashSet<string> names,
        string providerName,
        string? providerKey,
        string expectedVersion,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(names);
        Argument.IsNotNull(expectedVersion);

        var version = await EntityFrameworkEnlistment
            .RunAsync(
                dbFactory,
                unitOfWork,
                _Owner,
                _Operation,
                (db, ct) =>
                {
                    // Even an unchanged save: a replay that does not run the caller's code again would skip the
                    // version check.
                    if (unitOfWork.Resource is { IsOwned: false })
                    {
                        unitOfWork.PreventRetry(_ReplayPreventedReason);
                    }

                    // Held even when nothing changes, because the unit's other writes rely on the version until it
                    // commits.
                    return _SaveGroupAsync(
                        db,
                        names,
                        providerName,
                        providerKey,
                        expectedVersion,
                        inserted,
                        updated,
                        deleted,
                        holdGroup: true,
                        ct
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        _SyncCacheAfterCommit(unitOfWork, inserted.Concat(updated).Concat(deleted));

        return version;
    }

    /// <summary>
    /// Checks the group's version, writes the changes, and returns the version they leave. With
    /// <paramref name="holdGroup"/>, no other transaction can change a name of the group until this one ends.
    /// </summary>
    /// <remarks>
    /// The hold does not depend on the transaction's isolation level or the database engine. A stored row is held by an
    /// update that keeps its value, and an absent name by <see cref="SettingValueNameHold"/>. Both see committed rows a
    /// snapshot hides, so a snapshot taken before another save committed fails here (a serialization failure or a unique
    /// violation) instead of passing the check on old rows. A named lock would miss that case.
    /// </remarks>
    private static async Task<string> _SaveGroupAsync(
        TContext db,
        HashSet<string> names,
        string providerName,
        string? providerKey,
        string expectedVersion,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        bool holdGroup,
        CancellationToken cancellationToken
    )
    {
        var set = db.Set<SettingValueRecord>();
        var group = set.AsNoTracking()
            .Where(s => names.Contains(s.Name) && s.ProviderName == providerName && s.ProviderKey == providerKey);

        if (holdGroup)
        {
            // Before the read, so at read committed the read sees what the transaction it waited for committed.
            await group
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Value, x => x.Value), cancellationToken)
                .ConfigureAwait(false);
        }

        var current = await group.ToListAsync(cancellationToken).ConfigureAwait(false);

        if (
            !string.Equals(
                SettingValueVersion.Compute(providerName, providerKey, names, current),
                expectedVersion,
                StringComparison.Ordinal
            )
        )
        {
            throw new DBConcurrencyException(_VersionConflictMessage);
        }

        if (holdGroup)
        {
            await SettingValueNameHold
                .TakeAsync(
                    db,
                    names.Except(current.Select(x => x.Name), StringComparer.Ordinal),
                    providerName,
                    providerKey,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        if (inserted.Count != 0 || updated.Count != 0 || deleted.Count != 0)
        {
            set.AddRange(inserted);
            set.UpdateRange(updated);
            set.RemoveRange(deleted);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        // Read the resulting rows inside the transaction, not through a later GET that could observe another save.
        return SettingValueVersion.Compute(
            providerName,
            providerKey,
            names,
            await group.ToListAsync(cancellationToken).ConfigureAwait(false)
        );
    }

    private void _SyncCacheAfterCommit(IUnitOfWork unitOfWork, IEnumerable<SettingValueRecord> records)
    {
        if (!WritesCache)
        {
            return;
        }

        foreach (var scope in records.GroupBy(record => (record.ProviderName, record.ProviderKey)))
        {
            SettingValueCacheInvalidation.SyncAfterCommit(
                unitOfWork,
                cache,
                this,
                scope.Select(record => record.Name).Distinct(StringComparer.Ordinal).ToArray(),
                scope.Key.ProviderName,
                scope.Key.ProviderKey,
                _cacheExpiration,
                logger
            );
        }
    }

    /// <summary>
    /// Writes the committed rows to the cache, removing a scope's entries when that fails, and never throws: cache
    /// maintenance cannot reverse the repository's durable write. It ignores the caller's token, because a caller that
    /// stops waiting must not leave the cache serving the value it replaced.
    /// </summary>
    private async Task _WriteCacheAsync(
        IReadOnlyCollection<SettingValueRecord> written,
        IReadOnlyCollection<SettingValueRecord> deleted
    )
    {
        if (!WritesCache)
        {
            return;
        }

        foreach (var scope in written.Concat(deleted).GroupBy(record => (record.ProviderName, record.ProviderKey)))
        {
            await SettingValueCacheInvalidation
                .SyncOrRemoveAsync(
                    cache,
                    this,
                    scope.Select(record => record.Name).Distinct(StringComparer.Ordinal).ToArray(),
                    scope.Key.ProviderName,
                    scope.Key.ProviderKey,
                    _cacheExpiration,
                    logger
                )
                .ConfigureAwait(false);
        }
    }
}
