// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Runtime.ExceptionServices;
using Headless.Caching;
using Headless.Checks;
using Headless.Domain;
using Headless.EntityFramework;
using Headless.EntityFramework.Internal;
using Headless.MultiTenancy;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Permissions;

/// <summary>
/// EF Core implementation of <see cref="IPermissionGrantRepository"/> that manages permission grant
/// records through <typeparamref name="TContext"/>.
/// </summary>
/// <remarks>
/// <para>
/// Each operation creates a short-lived, non-tracking context from
/// <c>IDbContextFactory&lt;<typeparamref name="TContext"/>&gt;</c> and disposes it immediately. An enlisted operation's
/// context runs on the caller's unit-of-work connection and transaction instead, and its cache write waits for the
/// unit to commit.
/// </para>
/// <para>
/// Reads and deletes are scoped to the current tenant, the same as the relational repository: a null tenant matches
/// only the host's rows. The repository applies the predicate itself rather than relying on a context query filter,
/// because a plain <see cref="DbContext"/> has none and the same provider target (a role name such as <c>admin</c>)
/// repeats across tenants.
/// </para>
/// </remarks>
/// <typeparam name="TContext">The consumer's <see cref="DbContext"/> that maps the permissions entities.</typeparam>
/// <param name="dbFactory">Factory used to create <typeparamref name="TContext"/> instances per operation.</param>
/// <param name="cache">
/// The permission-grant cache shared with <c>PermissionGrantStore</c>. A write here syncs the current status into the
/// affected cache entry (undefined for a delete), so a direct repository write (bypassing <c>IPermissionManager</c>) is
/// reflected on the next read. Storing rather than removing keeps out a reader that loaded the rows before the write:
/// readers fill only an absent entry.
/// </param>
/// <param name="currentTenant">
/// Scopes reads and deletes to the current tenant, and restores the write's tenant for a cache write that runs after
/// the unit commits.
/// </param>
/// <param name="managementOptions">Supplies the cache entry lifetime the grant store uses.</param>
/// <param name="logger">Logs a cache write that fails after the unit committed.</param>
/// <param name="writeGuardBypass">
/// Lets a host write (no ambient tenant, records without a tenant) through the Headless tenant write guard; absent when
/// the host does not use Headless EF Core.
/// </param>
internal sealed class EfPermissionGrantRepository<TContext>(
    IDbContextFactory<TContext> dbFactory,
    ICache<PermissionGrantCacheItem> cache,
    ICurrentTenant currentTenant,
    IOptions<PermissionManagementOptions> managementOptions,
    ILogger<EfPermissionGrantRepository<TContext>> logger,
    ITenantWriteGuardBypass? writeGuardBypass = null,
    TimeProvider? timeProvider = null
) : IPermissionGrantRepository, IPermissionGrantRepositoryForStore
    where TContext : DbContext
{
    private const string _ReplayPreventedReason =
        "A permission grant write joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (a RunAsync block) to keep the save replayable.";

    private const string _VersionConflictMessage = "The permission grants changed after the version was read.";

    private const string _Owner = "the EF Core permissions storage";
    private const string _Operation = "permission grant";

    private readonly TimeSpan _cacheExpiration = managementOptions.Value.GrantCacheExpiration;
    private readonly IOptions<PermissionManagementOptions> _managementOptions = managementOptions;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private bool WritesCache { get; init; } = true;

    IPermissionGrantRepository IPermissionGrantRepositoryForStore.ForStore(ICache<PermissionGrantCacheItem> storeCache)
    {
        return ReferenceEquals(storeCache, cache)
            ? new EfPermissionGrantRepository<TContext>(
                dbFactory,
                cache,
                currentTenant,
                _managementOptions,
                logger,
                writeGuardBypass,
                _timeProvider
            )
            {
                WritesCache = false,
            }
            : this;
    }

    /// <summary>
    /// Returns the first grant record matching <paramref name="name"/>, <paramref name="providerName"/>,
    /// and <paramref name="providerKey"/>, ordered by <c>Id</c>, or <see langword="null"/> if none exists.
    /// </summary>
    public async Task<PermissionGrantRecord?> FindAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        PermissionGrantScopeValidation.ValidateName(name);
        var tenantId = PermissionGrantScopeValidation.ValidateReadScope(providerName, providerKey, currentTenant.Id);

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
                    _Grants(db, tenantId)
                        .OrderBy(x => x.Id)
                        .FirstOrDefaultAsync(
                            s => s.Name == name && s.ProviderName == providerName && s.ProviderKey == providerKey,
                            ct
                        ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Returns all grant records for the given provider target, untracked.</summary>
    public async Task<List<PermissionGrantRecord>> GetListAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var tenantId = PermissionGrantScopeValidation.ValidateReadScope(providerName, providerKey, currentTenant.Id);

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
                    _Grants(db, tenantId)
                        .Where(s => s.ProviderName == providerName && s.ProviderKey == providerKey)
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>Returns all grant records for the given provider keys in the current tenant, untracked.</summary>
    public async Task<List<PermissionGrantRecord>> GetListAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        var tenantId = PermissionGrantScopeValidation.ValidateProviderKeysScope(
            providerName,
            providerKeys,
            currentTenant.Id
        );

        if (providerKeys.Count == 0)
        {
            return [];
        }

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
                    _Grants(db, tenantId)
                        .Where(s => s.ProviderName == providerName && providerKeys.Contains(s.ProviderKey))
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns all grant records whose provider key starts with <paramref name="providerKeyPrefix"/> in the current
    /// tenant, untracked.
    /// </summary>
    public async Task<List<PermissionGrantRecord>> GetListByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        var tenantId = PermissionGrantScopeValidation.ValidatePrefixScope(
            providerName,
            providerKeyPrefix,
            currentTenant.Id
        );

        var pattern = SqlLikePattern.StartsWith(providerKeyPrefix);
        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
                    _Grants(db, tenantId)
                        .Where(s =>
                            s.ProviderName == providerName
                            && EF.Functions.Like(s.ProviderKey, pattern, SqlLikePattern.EscapeCharacter)
                        )
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns grant records whose permission name is in <paramref name="names"/> for the given provider
    /// target, untracked. Filters in-database with a <c>Contains</c> predicate.
    /// </summary>
    public async Task<List<PermissionGrantRecord>> GetListAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        PermissionGrantScopeValidation.ValidateNames(names);
        var tenantId = PermissionGrantScopeValidation.ValidateReadScope(providerName, providerKey, currentTenant.Id);

        if (names.Count == 0)
        {
            return [];
        }

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
                    _Grants(db, tenantId)
                        .Where(s =>
                            names.Contains(s.Name) && s.ProviderName == providerName && s.ProviderKey == providerKey
                        )
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Returns grant records whose permission name is in <paramref name="names"/> and whose provider key is
    /// in <paramref name="providerKeys"/>, untracked. Filters in-database with <c>Contains</c> predicates.
    /// </summary>
    public async Task<List<PermissionGrantRecord>> GetListAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        PermissionGrantScopeValidation.ValidateNames(names);
        var tenantId = PermissionGrantScopeValidation.ValidateNamesAndProviderKeysScope(
            providerName,
            providerKeys,
            currentTenant.Id
        );

        if (names.Count == 0 || providerKeys.Count == 0)
        {
            return [];
        }

        return await dbFactory
            .RunAutonomousStatementAsync(
                (db, ct) =>
                    _Grants(db, tenantId)
                        .Where(s =>
                            names.Contains(s.Name)
                            && s.ProviderName == providerName
                            && providerKeys.Contains(s.ProviderKey)
                        )
                        .ToListAsync(ct),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task InsertAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken = default)
    {
        return InsertManyAsync([permissionGrant], cancellationToken);
    }

    public Task InsertManyAsync(
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken = default
    )
    {
        return _SaveAsync(
            PermissionGrantScopeValidation.Materialize(permissionGrants, cancellationToken),
            [],
            cancellationToken
        );
    }

    /// <summary>Deletes the grant record when it belongs to the current tenant; another tenant's record is left alone.</summary>
    public Task DeleteAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken)
    {
        return DeleteManyAsync([permissionGrant], cancellationToken);
    }

    /// <summary>
    /// Deletes the supplied grant records that belong to the current tenant; another tenant's records are left alone.
    /// </summary>
    public Task DeleteManyAsync(
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken = default
    )
    {
        return permissionGrants.Count == 0
            ? Task.CompletedTask
            : _SaveAsync(
                [],
                _OwnedBy(PermissionGrantScopeValidation.ValidateTenantId(currentTenant.Id), permissionGrants),
                cancellationToken
            );
    }

    /// <summary>
    /// Deletes the supplied records that belong to the current tenant and inserts the new ones in one transaction, so
    /// both commit or neither does.
    /// </summary>
    public Task SaveAsync(
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        var records = PermissionGrantScopeValidation.Materialize(inserted, cancellationToken);
        var owned =
            deleted.Count == 0
                ? []
                : _OwnedBy(PermissionGrantScopeValidation.ValidateTenantId(currentTenant.Id), deleted);

        return _SaveAsync(records, owned, cancellationToken);
    }

    private async Task _SaveAsync(
        List<PermissionGrantRecord> inserted,
        List<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken
    )
    {
        if (inserted.Count == 0 && deleted.Count == 0)
        {
            return;
        }

        await dbFactory
            .WriteInTransactionAsync(
                async (db, ct) => await _WriteAsync(db, inserted, deleted, beforeWrite: null, ct).ConfigureAwait(false),
                cancellationToken
            )
            .ConfigureAwait(false);
        await _WriteCacheAsync(inserted, deleted).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<string> SaveIfVersionAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        string expectedVersion,
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(names);
        PermissionGrantScopeValidation.ValidateNames(names);
        Argument.IsNotNull(expectedVersion);
        var tenantId = PermissionGrantScopeValidation.ValidateReadScope(providerName, providerKey, currentTenant.Id);
        var records = PermissionGrantScopeValidation.Materialize(inserted, cancellationToken);
        var owned = _OwnedBy(tenantId, deleted);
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
                                            tenantId,
                                            expectedVersion,
                                            records,
                                            owned,
                                            holdScope: records.Count != 0 || owned.Count != 0,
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
                    PermissionGrantVersion.Compute(
                        providerName,
                        providerKey,
                        tenantId,
                        names,
                        await GetListAsync(names, providerName, providerKey, ct).ConfigureAwait(false)
                    ),
                expectedVersion,
                _VersionConflictMessage,
                cancellationToken
            )
            .ConfigureAwait(false);

        // The write committed, so a cache fault is logged and its entries removed, never reported as a failed save.
        await _WriteCacheAsync(records, owned).ConfigureAwait(false);

        return committedVersion;
    }

    public Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        var tenantId = PermissionGrantScopeValidation.ValidateReadScope(providerName, providerKey, currentTenant.Id);

        return EntityFrameworkEnlistment.RunAsync(
            dbFactory,
            unitOfWork,
            _Owner,
            _Operation,
            (db, ct) =>
                _Grants(db, tenantId)
                    .Where(s => s.ProviderName == providerName && s.ProviderKey == providerKey)
                    .ToListAsync(ct),
            cancellationToken
        );
    }

    public Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        var tenantId = PermissionGrantScopeValidation.ValidateProviderKeysScope(
            providerName,
            providerKeys,
            currentTenant.Id
        );

        return EntityFrameworkEnlistment.RunAsync(
            dbFactory,
            unitOfWork,
            _Owner,
            _Operation,
            (db, ct) =>
                providerKeys.Count == 0
                    ? Task.FromResult(new List<PermissionGrantRecord>())
                    : _Grants(db, tenantId)
                        .Where(s => s.ProviderName == providerName && providerKeys.Contains(s.ProviderKey))
                        .ToListAsync(ct),
            cancellationToken
        );
    }

    public Task<List<PermissionGrantRecord>> GetListByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        var tenantId = PermissionGrantScopeValidation.ValidatePrefixScope(
            providerName,
            providerKeyPrefix,
            currentTenant.Id
        );

        var pattern = SqlLikePattern.StartsWith(providerKeyPrefix);

        return EntityFrameworkEnlistment.RunAsync(
            dbFactory,
            unitOfWork,
            _Owner,
            _Operation,
            (db, ct) =>
                _Grants(db, tenantId)
                    .Where(s =>
                        s.ProviderName == providerName
                        && EF.Functions.Like(s.ProviderKey, pattern, SqlLikePattern.EscapeCharacter)
                    )
                    .ToListAsync(ct),
            cancellationToken
        );
    }

    public Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        PermissionGrantScopeValidation.ValidateNames(names);
        var tenantId = PermissionGrantScopeValidation.ValidateReadScope(providerName, providerKey, currentTenant.Id);

        return EntityFrameworkEnlistment.RunAsync(
            dbFactory,
            unitOfWork,
            _Owner,
            _Operation,
            (db, ct) =>
                names.Count == 0
                    ? Task.FromResult(new List<PermissionGrantRecord>())
                    : _Grants(db, tenantId)
                        .Where(s =>
                            names.Contains(s.Name) && s.ProviderName == providerName && s.ProviderKey == providerKey
                        )
                        .ToListAsync(ct),
            cancellationToken
        );
    }

    public async Task InsertManyEnlistedAsync(
        IUnitOfWork unitOfWork,
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        var grants = PermissionGrantScopeValidation.Materialize(permissionGrants, cancellationToken);

        await EntityFrameworkEnlistment
            .RunAsync(
                dbFactory,
                unitOfWork,
                _Owner,
                _Operation,
                (db, ct) =>
                {
                    if (grants.Count == 0)
                    {
                        return Task.FromResult(0);
                    }

                    return _WriteAsync(db, grants, [], () => _PreventRetryWhenObserved(unitOfWork), ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (grants.Count != 0)
        {
            _WriteCacheAfterCommit(unitOfWork, grants, []);
        }
    }

    public async Task DeleteManyEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        var owned =
            permissionGrants.Count == 0
                ? []
                : _OwnedBy(PermissionGrantScopeValidation.ValidateTenantId(currentTenant.Id), permissionGrants);

        await EntityFrameworkEnlistment
            .RunAsync(
                dbFactory,
                unitOfWork,
                _Owner,
                _Operation,
                (db, ct) =>
                {
                    if (owned.Count == 0)
                    {
                        return Task.FromResult(0);
                    }

                    return _WriteAsync(db, [], owned, () => _PreventRetryWhenObserved(unitOfWork), ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        if (owned.Count != 0)
        {
            _WriteCacheAfterCommit(unitOfWork, [], owned);
        }
    }

    public async Task<string> SaveIfVersionEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        string expectedVersion,
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(names);
        PermissionGrantScopeValidation.ValidateNames(names);
        Argument.IsNotNull(expectedVersion);
        var tenantId = PermissionGrantScopeValidation.ValidateReadScope(providerName, providerKey, currentTenant.Id);
        var records = PermissionGrantScopeValidation.Materialize(inserted, cancellationToken);
        var owned = _OwnedBy(tenantId, deleted);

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
                        tenantId,
                        expectedVersion,
                        records,
                        owned,
                        holdScope: true,
                        beforeWrite: () => _PreventRetryWhenObserved(unitOfWork),
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);

        _WriteCacheAfterCommit(unitOfWork, records, owned);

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

    private void _WriteCacheAfterCommit(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<PermissionGrantRecord> written,
        IReadOnlyCollection<PermissionGrantRecord> deleted
    )
    {
        if (!WritesCache)
        {
            return;
        }

        foreach (
            var scope in written
                .Concat(deleted)
                .GroupBy(record => (record.TenantId, record.ProviderName, record.ProviderKey))
        )
        {
            using var tenant = _EnterCacheTenant(scope.Key.TenantId);
            PermissionGrantCacheInvalidation.SyncAfterCommit(
                unitOfWork,
                cache,
                this,
                currentTenant,
                scope.Select(record => record.Name).Distinct(StringComparer.Ordinal).ToArray(),
                scope.Key.ProviderName,
                scope.Key.ProviderKey,
                _cacheExpiration,
                logger
            );
        }
    }

    /// <summary>
    /// Writes the committed rows to the cache under each row's tenant, removing a scope's entries when that fails, and
    /// never throws: cache maintenance cannot reverse the repository's durable write. It ignores the caller's token,
    /// because a caller that stops waiting must not leave the cache serving the value it replaced.
    /// </summary>
    private async Task _WriteCacheAsync(
        IReadOnlyCollection<PermissionGrantRecord> written,
        IReadOnlyCollection<PermissionGrantRecord> deleted
    )
    {
        if (!WritesCache)
        {
            return;
        }

        foreach (
            var scope in written
                .Concat(deleted)
                .GroupBy(record => (record.TenantId, record.ProviderName, record.ProviderKey))
        )
        {
            using var tenant = _EnterCacheTenant(scope.Key.TenantId);

            await PermissionGrantCacheInvalidation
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

    private IDisposable? _EnterCacheTenant(string? tenantId) =>
        string.Equals(currentTenant.Id, tenantId, StringComparison.Ordinal) ? null : currentTenant.Change(tenantId);

    /// <summary>The grant rows of <paramref name="tenantId"/> only; a null tenant selects the host's rows.</summary>
    private static IQueryable<PermissionGrantRecord> _Grants(TContext db, string? tenantId, bool tracking = false)
    {
        IQueryable<PermissionGrantRecord> grants = db.Set<PermissionGrantRecord>();

        if (!tracking)
        {
            grants = grants.AsNoTracking();
        }

        // Two shapes instead of one null-safe comparison: each matches one of the filtered unique indexes, and neither
        // depends on the context's null-comparison semantics.
        return tenantId is null ? grants.Where(x => x.TenantId == null) : grants.Where(x => x.TenantId == tenantId);
    }

    private static List<PermissionGrantRecord> _OwnedBy(
        string? tenantId,
        IEnumerable<PermissionGrantRecord> permissionGrants
    )
    {
        return [.. permissionGrants.Where(x => string.Equals(x.TenantId, tenantId, StringComparison.Ordinal))];
    }

    /// <summary>Holds the scopes of the records, then writes them.</summary>
    private async Task<int> _WriteAsync(
        TContext db,
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        Action? beforeWrite,
        CancellationToken cancellationToken
    )
    {
        // First, because a write that skips it can change a group a versioned save has already checked. The tenant is
        // the record's own, so a host write holds the host's row.
        var scopes = inserted.Concat(deleted).Select(x => new[] { x.TenantId, x.ProviderName, x.ProviderKey });
        await EfScopeHold
            .TakeAsync<PermissionGrantScope>(
                db,
                scopes,
                PermissionsStorageOptionsRules.ScopeLengthOptions,
                beforeWrite,
                cancellationToken
            )
            .ConfigureAwait(false);

        return await _SaveChangesAsync(db, inserted, deleted, removeOnlyStored: true, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Tracks and saves the records, inside the host-write bypass when they are host records.</summary>
    private async Task<int> _SaveChangesAsync(
        TContext db,
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        bool removeOnlyStored,
        CancellationToken cancellationToken
    )
    {
        // The bypass opens before tracking: a HeadlessDbContext checks an added tenant-owned entry's tenant when the
        // entry is tracked, not only when it is saved.
        using (_BeginHostWrite([.. inserted, .. deleted]))
        {
            // EF orders a delete before an insert that reuses its unique key.
            var set = db.Set<PermissionGrantRecord>();

            if (removeOnlyStored)
            {
                var tenantId = currentTenant.Id;
                await EfStoreDelete
                    .RemoveStoredAsync(
                        db,
                        deleted.Select(static x => x.Id),
                        chunk => _Grants(db, tenantId, tracking: true).Where(x => chunk.Contains(x.Id)),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            else
            {
                set.RemoveRange(deleted);
            }

            set.AddRange(inserted);
            _StampCreatedAt(db, inserted);

            return await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void _StampCreatedAt(TContext db, IReadOnlyCollection<PermissionGrantRecord> inserted)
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

    /// <summary>
    /// Checks the group's version, writes the changes, and returns the version they leave. With
    /// <paramref name="holdScope"/>, no other write to the group's scope can come between the check and the end of the
    /// transaction, whatever its isolation level.
    /// </summary>
    private async Task<string> _SaveGroupAsync(
        TContext db,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        string? tenantId,
        string expectedVersion,
        List<PermissionGrantRecord> inserted,
        List<PermissionGrantRecord> deleted,
        bool holdScope,
        Action? beforeWrite,
        CancellationToken cancellationToken
    )
    {
        var group = _Grants(db, tenantId)
            .Where(s => names.Contains(s.Name) && s.ProviderName == providerName && s.ProviderKey == providerKey);

        if (holdScope)
        {
            // Before the read, so at read committed the read sees what the transaction it waited for committed.
            await EfScopeHold
                .TakeAsync<PermissionGrantScope>(
                    db,
                    [
                        [tenantId, providerName, providerKey],
                    ],
                    PermissionsStorageOptionsRules.ScopeLengthOptions,
                    beforeWrite,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        var current = await group.ToListAsync(cancellationToken).ConfigureAwait(false);

        if (
            !string.Equals(
                PermissionGrantVersion.Compute(providerName, providerKey, tenantId, names, current),
                expectedVersion,
                StringComparison.Ordinal
            )
        )
        {
            throw new DBConcurrencyException(_VersionConflictMessage);
        }

        if (inserted.Count == 0 && deleted.Count == 0)
        {
            // The check proved the version. A second read could see another save's commit and return a version whose values
            // the caller never saw.
            return expectedVersion;
        }

        await _SaveChangesAsync(db, inserted, deleted, removeOnlyStored: false, cancellationToken)
            .ConfigureAwait(false);

        // Read the resulting rows inside the transaction, not through a later GET that could observe another save.
        return PermissionGrantVersion.Compute(
            providerName,
            providerKey,
            tenantId,
            names,
            await group.ToListAsync(cancellationToken).ConfigureAwait(false)
        );
    }

    /// <summary>
    /// Opens the tenant write guard for a host write: no ambient tenant and only records without a tenant. Host grants
    /// are a supported shape (the same grant can exist per tenant and for the host), but the guard refuses every
    /// tenant-owned write made without an ambient tenant. A write that names a tenant stays guarded.
    /// </summary>
    private IDisposable? _BeginHostWrite(IReadOnlyCollection<PermissionGrantRecord> grants)
    {
        if (writeGuardBypass is null || currentTenant.Id is not null || grants.Any(x => x.TenantId is not null))
        {
            return null;
        }

        return writeGuardBypass.BeginBypass();
    }
}
