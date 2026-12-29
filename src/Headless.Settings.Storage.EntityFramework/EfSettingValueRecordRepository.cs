// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.ExceptionServices;
using Headless.Caching;
using Headless.Checks;
using Headless.Domain;
using Headless.EntityFramework;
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
/// <param name="valueCache">
/// The setting-value cache shared with <c>SettingValueStore</c>, the named one when
/// <see cref="SettingManagementOptions.SettingValueCacheName"/> is set. A write here syncs the current value into the
/// affected cache entry (an empty item for a delete), so a direct repository write (bypassing <c>ISettingManager</c>)
/// is reflected on the next read and a concurrent reader's older load cannot overwrite it.
/// </param>
/// <param name="options">Supplies the cache entry lifetime the value store uses.</param>
internal sealed class EfSettingValueRecordRepository<TContext>(
    IDbContextFactory<TContext> dbFactory,
    SettingValueCache valueCache,
    IOptions<SettingManagementOptions> options,
    ILogger<EfSettingValueRecordRepository<TContext>> logger,
    TimeProvider? timeProvider = null
) : ISettingValueRecordRepository, ISettingValueRepositoryForStore
    where TContext : DbContext
{
    private const string _ReplayPreventedReason =
        "A setting write joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (a RunAsync block) to keep the save replayable.";

    private const string _VersionConflictMessage = "The setting values changed after the version was read.";

    private const string _Owner = "the EF Core settings storage";
    private const string _Operation = "setting value";

    private readonly TimeSpan _cacheExpiration = options.Value.ValueCacheExpiration;
    private readonly IOptions<SettingManagementOptions> _options = options;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private bool WritesCache { get; init; } = true;

    ISettingValueRecordRepository ISettingValueRepositoryForStore.ForStore(ICache<SettingValueCacheItem> storeCache)
    {
        return ReferenceEquals(storeCache, valueCache.Cache)
            ? new EfSettingValueRecordRepository<TContext>(dbFactory, valueCache, _options, logger, _timeProvider)
            {
                WritesCache = false,
            }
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
        SettingValueScopeValidation.ValidateName(name);
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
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
        SettingValueScopeValidation.ValidateName(name);
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
                {
                    var query = db.Set<SettingValueRecord>().AsNoTracking().Where(s => s.Name == name);

                    if (providerName != null)
                    {
                        query = query.Where(s => s.ProviderName == providerName);
                    }

                    if (providerKey != null)
                    {
                        query = query.Where(s => s.ProviderKey == providerKey);
                    }

                    return query.ToListAsync(ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<List<SettingValueRecord>> GetListAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        SettingValueScopeValidation.ValidateNames(names);
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);

        if (names.Count == 0)
        {
            return [];
        }

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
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
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
                    db.Set<SettingValueRecord>()
                        .AsNoTracking()
                        .Where(s => s.ProviderName == providerName && s.ProviderKey == providerKey)
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public Task InsertAsync(SettingValueRecord setting, CancellationToken cancellationToken = default)
    {
        return SaveAsync([setting], [], [], cancellationToken);
    }

    /// <inheritdoc/>
    public Task UpdateAsync(SettingValueRecord setting, CancellationToken cancellationToken = default)
    {
        return SaveAsync([], [setting], [], cancellationToken);
    }

    /// <inheritdoc/>
    public Task DeleteAsync(
        IReadOnlyCollection<SettingValueRecord> settings,
        CancellationToken cancellationToken = default
    )
    {
        return SaveAsync([], [], settings, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task SaveAsync(
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        SettingValueScopeValidation.ValidateInsertedScopes(inserted);

        if (inserted.Count == 0 && updated.Count == 0 && deleted.Count == 0)
        {
            return;
        }

        await dbFactory
            .WriteInTransactionAsync(
                async (db, ct) =>
                    await _WriteAsync(db, inserted, updated, deleted, beforeWrite: null, ct).ConfigureAwait(false),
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
        SettingValueScopeValidation.ValidateNames(names);
        Argument.IsNotNull(expectedVersion);
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);
        SettingValueScopeValidation.ValidateInsertedScopes(inserted);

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
                                    // Not a snapshot level: the scope row makes a competing save wait, and at read
                                    // committed the waiting save then reads what the other one committed.
                                    await using var transaction = await db
                                        .Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
                                        .ConfigureAwait(false);

                                    // An unchanged save writes nothing, so it does not hold the scope either.
                                    var result = await _SaveGroupAsync(
                                            db,
                                            names,
                                            providerName,
                                            providerKey,
                                            expectedVersion,
                                            inserted,
                                            updated,
                                            deleted,
                                            holdScope: inserted.Count != 0 || updated.Count != 0 || deleted.Count != 0,
                                            beforeWrite: null,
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
        SettingValueScopeValidation.ValidateNames(names);
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);

        return EntityFrameworkEnlistment.RunAsync(
            dbFactory,
            unitOfWork,
            _Owner,
            _Operation,
            (db, ct) =>
                names.Count == 0
                    ? Task.FromResult(new List<SettingValueRecord>())
                    : db.Set<SettingValueRecord>()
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
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);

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
        SettingValueScopeValidation.ValidateInsertedScopes(inserted);
        var isEmpty = inserted.Count == 0 && updated.Count == 0 && deleted.Count == 0;

        await EntityFrameworkEnlistment
            .RunAsync(
                dbFactory,
                unitOfWork,
                _Owner,
                _Operation,
                (db, ct) =>
                {
                    if (isEmpty)
                    {
                        return Task.FromResult(0);
                    }

                    return _WriteAsync(
                        db,
                        inserted,
                        updated,
                        deleted,
                        beforeWrite: () => _PreventRetryWhenObserved(unitOfWork),
                        ct
                    );
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (!isEmpty)
        {
            _SyncCacheAfterCommit(unitOfWork, inserted.Concat(updated).Concat(deleted));
        }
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
        SettingValueScopeValidation.ValidateNames(names);
        Argument.IsNotNull(expectedVersion);
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);
        SettingValueScopeValidation.ValidateInsertedScopes(inserted);

        var version = await EntityFrameworkEnlistment
            .RunAsync(
                dbFactory,
                unitOfWork,
                _Owner,
                _Operation,
                (db, ct) =>
                    // Held even when nothing changes, because the unit's other writes rely on the version until it
                    // commits. Marked then too: a replay that does not run the caller's code again would skip the
                    // version check.
                    _SaveGroupAsync(
                        db,
                        names,
                        providerName,
                        providerKey,
                        expectedVersion,
                        inserted,
                        updated,
                        deleted,
                        holdScope: true,
                        beforeWrite: () => _PreventRetryWhenObserved(unitOfWork),
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        _SyncCacheAfterCommit(unitOfWork, inserted.Concat(updated).Concat(deleted));

        return version;
    }

    // The enlisted context is not the owner's, so an observed unit's owner (the EF save pipeline) cannot restore this
    // write on replay; only an owned unit re-runs the caller's block. Marked once the write's keys fit their columns.
    private static void _PreventRetryWhenObserved(IUnitOfWork unitOfWork)
    {
        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }
    }

    /// <summary>Holds the scopes of the records, then writes them.</summary>
    private async Task<int> _WriteAsync(
        TContext db,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        Action? beforeWrite,
        CancellationToken cancellationToken
    )
    {
        // First, because a write that skips it can change a group a versioned save has already checked.
        var scopes = inserted.Concat(updated).Concat(deleted).Select(x => new[] { x.ProviderName, x.ProviderKey });
        await EfScopeHold
            .TakeAsync<SettingValueScope>(
                db,
                scopes,
                SettingsStorageOptionsRules.ScopeLengthOptions,
                beforeWrite,
                cancellationToken
            )
            .ConfigureAwait(false);

        var set = db.Set<SettingValueRecord>();

        // Stage deletes first so EF query identity resolution does not detach an insert or flip an update to deleted.
        await EfStoreDelete
            .RemoveStoredAsync(
                db,
                deleted.Select(static x => x.Id),
                chunk => set.Where(x => chunk.Contains(x.Id)),
                cancellationToken
            )
            .ConfigureAwait(false);
        set.AddRange(inserted);
        _StampCreatedAt(db, inserted);
        await db.UpdateFromStoredAsync(updated, cancellationToken).ConfigureAwait(false);
        _ApplyUpdateAudit(db, updated);

        return await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks the group's version, writes the changes, and returns the version they leave. With
    /// <paramref name="holdScope"/>, no other write to the group's scope can come between the check and the end of the
    /// transaction, whatever its isolation level.
    /// </summary>
    private async Task<string> _SaveGroupAsync(
        TContext db,
        HashSet<string> names,
        string providerName,
        string? providerKey,
        string expectedVersion,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        bool holdScope,
        Action? beforeWrite,
        CancellationToken cancellationToken
    )
    {
        var set = db.Set<SettingValueRecord>();
        var group = set.AsNoTracking()
            .Where(s => names.Contains(s.Name) && s.ProviderName == providerName && s.ProviderKey == providerKey);

        if (holdScope)
        {
            // Before the read, so at read committed the read sees what the transaction it waited for committed.
            await EfScopeHold
                .TakeAsync<SettingValueScope>(
                    db,
                    [
                        [providerName, providerKey],
                    ],
                    SettingsStorageOptionsRules.ScopeLengthOptions,
                    beforeWrite,
                    cancellationToken
                )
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

        if (inserted.Count == 0 && updated.Count == 0 && deleted.Count == 0)
        {
            // The check proved the version. A second read could see another save's commit and return a version whose values
            // the caller never saw.
            return expectedVersion;
        }

        set.AddRange(inserted);
        _StampCreatedAt(db, inserted);
        await db.UpdateFromStoredAsync(updated, cancellationToken).ConfigureAwait(false);
        _ApplyUpdateAudit(db, updated);
        set.RemoveRange(deleted);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Read the resulting rows inside the transaction, not through a later GET that could observe another save.
        return SettingValueVersion.Compute(
            providerName,
            providerKey,
            names,
            await group.ToListAsync(cancellationToken).ConfigureAwait(false)
        );
    }

    private void _StampCreatedAt(TContext db, IReadOnlyCollection<SettingValueRecord> inserted)
    {
        if (inserted.Count == 0 || db is IHeadlessDbContextRuntimeOwner)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();

        foreach (var record in inserted)
        {
            if (record.CreatedAt == default)
            {
                db.Entry(record).Property(nameof(ICreateAudit.CreatedAt)).CurrentValue = now;
            }
        }
    }

    private void _ApplyUpdateAudit(TContext db, IReadOnlyCollection<SettingValueRecord> updated)
    {
        if (updated.Count == 0)
        {
            return;
        }

        var stampUpdatedAt = db is not IHeadlessDbContextRuntimeOwner;
        var now = stampUpdatedAt ? _timeProvider.GetUtcNow() : default;

        foreach (var record in updated)
        {
            var entry = db.Entry(record);

            // Preserve the stored CreatedAt so detached updates constructed with default CreatedAt never overwrite it.
            var createdAt = entry.Property(nameof(ICreateAudit.CreatedAt));
            createdAt.CurrentValue = createdAt.OriginalValue;
            createdAt.IsModified = false;

            // HeadlessDbContext stamps UpdatedAt in its audit save-entry processor; plain DbContext has none.
            if (stampUpdatedAt)
            {
                var updatedAt = entry.Property(nameof(IUpdateAudit.UpdatedAt));
                updatedAt.CurrentValue = now;
                updatedAt.IsModified = true;
            }
        }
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
                valueCache.Cache,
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
                    valueCache.Cache,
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
