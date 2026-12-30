// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Headless.Checks;
using Headless.MultiTenancy;
using Headless.Sql;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Permissions;

/// <summary>
/// The relational <see cref="IPermissionGrantRepository"/>, written once over <see cref="ISqlDialect"/>. Reads and
/// deletes are scoped to the current tenant; list filters bind the whole list as one parameter. The enlisted members
/// run the same statements on a caller's unit-of-work connection and transaction instead of their own.
/// </summary>
#pragma warning disable CA2100 // SQL text interpolates only validated schema and table identifiers; values are parameters.
internal sealed class RelationalPermissionGrantRepository(
    RelationalPermissionsTables tables,
    RelationalPermissionsOptions options,
    IServiceProvider services,
    TimeProvider timeProvider
) : IPermissionGrantRepository
{
    private const string _ReplayPreventedReason =
        "A permission grant write joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (a RunAsync block) to keep the save replayable.";

    private const string _VersionConflictMessage = "The permission grants changed after the version was read.";

    /// <summary>
    /// Keeps statements bounded for predictable parse and lock duration: 100 rows use 700 parameters, well below
    /// SQL Server's 2,100-parameter ceiling.
    /// </summary>
    private const int _MaxRowsPerInsert = 100;

    private const string _Owner = "the relational permissions storage";
    private const string _Operation = "permission grant";

    /// <summary>
    /// Written text is unbounded: a parameter sized to the column would silently truncate an over-long value, where the
    /// column must reject it.
    /// </summary>
    private static readonly SqlColumnType _Written = SqlColumnType.Text(-1);

    private static readonly string[] _InsertColumns =
    [
        "Id",
        "Name",
        "ProviderName",
        "ProviderKey",
        "TenantId",
        "IsGranted",
        "CreatedAt",
    ];

    private readonly ISqlDialect _dialect = tables.Dialect;

    /// <summary>Read per statement, so a lookup parameter is sized to the column the options configured.</summary>
    private readonly PermissionsStorageOptions _lengths = tables.Options;
    private readonly string _select = _BuildSelect(tables);
    private readonly string _byTenant = _BuildByTenant(tables);

    private readonly string _byScope =
        $"{tables.Column("ProviderName")} = @ProviderName AND {tables.Column("ProviderKey")} = @ProviderKey";

    private readonly (string Column, int MaxLength)[] _scopeKey =
    [
        (tables.Column("TenantId"), tables.Options.PermissionGrantsTenantIdMaxLength),
        (tables.Column("ProviderName"), tables.Options.PermissionGrantsProviderNameMaxLength),
        (tables.Column("ProviderKey"), tables.Options.PermissionGrantsProviderKeyMaxLength),
    ];

    private readonly string _id = tables.Column("Id");
    private readonly string _name = tables.Column("Name");
    private readonly ConcurrentDictionary<int, string> _insertSql = new();

    public async Task<PermissionGrantRecord?> FindAsync(
        string name,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        PermissionGrantScopeValidation.ValidateName(name);
        var tenantId = _ValidateReadScope(providerName, providerKey);

        // The unique indexes allow one row per scope; the order picks the same one if a schema lacks them.
        var sql = $"{_select} WHERE {_name} = @Name AND {_byScope} AND {_byTenant} ORDER BY {_id};";

        var rows = await _ReadAsync(
                sql,
                command =>
                {
                    _AddFilter(command, "Name", _lengths.PermissionGrantsNameMaxLength, name);
                    _AddScope(command, providerName, providerKey, tenantId);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows is [var row, ..] ? row : null;
    }

    public Task<List<PermissionGrantRecord>> GetListAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var tenantId = _ValidateReadScope(providerName, providerKey);

        return _ReadAsync(
            $"{_select} WHERE {_byScope} AND {_byTenant};",
            command => _AddScope(command, providerName, providerKey, tenantId),
            cancellationToken
        );
    }

    public Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        var tenantId = _ValidateReadScope(providerName, providerKey);
        var (connection, transaction) = _Enlist(unitOfWork);

        return _ReadAsync(
            connection,
            transaction,
            $"{_select} WHERE {_byScope} AND {_byTenant};",
            command => _AddScope(command, providerName, providerKey, tenantId),
            cancellationToken
        );
    }

    public Task<List<PermissionGrantRecord>> GetListAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        var tenantId = _ValidateProviderKeysScope(providerName, providerKeys);

        if (providerKeys.Count == 0)
        {
            return Task.FromResult(new List<PermissionGrantRecord>());
        }

        var (sql, bind) = _ByProviderKeys(providerName, providerKeys, tenantId);

        return _ReadAsync(sql, bind, cancellationToken);
    }

    public Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        var tenantId = _ValidateProviderKeysScope(providerName, providerKeys);
        var (connection, transaction) = _Enlist(unitOfWork);

        if (providerKeys.Count == 0)
        {
            return Task.FromResult(new List<PermissionGrantRecord>());
        }

        var (sql, bind) = _ByProviderKeys(providerName, providerKeys, tenantId);

        return _ReadAsync(connection, transaction, sql, bind, cancellationToken);
    }

    public Task<List<PermissionGrantRecord>> GetListByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        var tenantId = _ValidatePrefixScope(providerName, providerKeyPrefix);
        var (sql, bind) = _ByProviderKeyPrefix(providerName, providerKeyPrefix, tenantId);

        return _ReadAsync(sql, bind, cancellationToken);
    }

    public Task<List<PermissionGrantRecord>> GetListByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        var tenantId = _ValidatePrefixScope(providerName, providerKeyPrefix);
        var (connection, transaction) = _Enlist(unitOfWork);
        var (sql, bind) = _ByProviderKeyPrefix(providerName, providerKeyPrefix, tenantId);

        return _ReadAsync(connection, transaction, sql, bind, cancellationToken);
    }

    public Task<List<PermissionGrantRecord>> GetListAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        PermissionGrantScopeValidation.ValidateNames(names);
        var tenantId = _ValidateReadScope(providerName, providerKey);

        if (names.Count == 0)
        {
            return Task.FromResult(new List<PermissionGrantRecord>());
        }

        var (sql, bind) = _ByNames(names, providerName, providerKey, tenantId);

        return _ReadAsync(sql, bind, cancellationToken);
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
        var tenantId = _ValidateReadScope(providerName, providerKey);
        var (connection, transaction) = _Enlist(unitOfWork);

        if (names.Count == 0)
        {
            return Task.FromResult(new List<PermissionGrantRecord>());
        }

        var (sql, bind) = _ByNames(names, providerName, providerKey, tenantId);

        return _ReadAsync(connection, transaction, sql, bind, cancellationToken);
    }

    public Task<List<PermissionGrantRecord>> GetListAsync(
        IReadOnlyCollection<string> names,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        PermissionGrantScopeValidation.ValidateNames(names);
        var tenantId = _ValidateProviderKeysScope(providerName, providerKeys);

        if (names.Count == 0 || providerKeys.Count == 0)
        {
            return Task.FromResult(new List<PermissionGrantRecord>());
        }

        var (sql, bind) = _ByNamesAndProviderKeys(names, providerName, providerKeys, tenantId);

        return _ReadAsync(sql, bind, cancellationToken);
    }

    public Task<List<PermissionGrantRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> names,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        PermissionGrantScopeValidation.ValidateNames(names);
        var tenantId = _ValidateProviderKeysScope(providerName, providerKeys);
        var (connection, transaction) = _Enlist(unitOfWork);

        if (names.Count == 0 || providerKeys.Count == 0)
        {
            return Task.FromResult(new List<PermissionGrantRecord>());
        }

        var (sql, bind) = _ByNamesAndProviderKeys(names, providerName, providerKeys, tenantId);

        return _ReadAsync(connection, transaction, sql, bind, cancellationToken);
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
        return _SaveAsync(_Materialize(permissionGrants, cancellationToken), [], cancellationToken);
    }

    public async Task InsertManyEnlistedAsync(
        IUnitOfWork unitOfWork,
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        var records = _Materialize(permissionGrants, cancellationToken);
        _EnsureScopesFit(records);
        var (connection, transaction) = _Enlist(unitOfWork);

        if (records.Count == 0)
        {
            return;
        }

        _PreventRetryWhenObserved(unitOfWork);
        await _HoldAsync(connection, transaction, _Scopes(records), cancellationToken).ConfigureAwait(false);
        await _InsertAsync(connection, transaction, records, cancellationToken).ConfigureAwait(false);
    }

    private async Task _InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        List<PermissionGrantRecord> records,
        CancellationToken cancellationToken
    )
    {
        for (var offset = 0; offset < records.Count; offset += _MaxRowsPerInsert)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rowCount = Math.Min(_MaxRowsPerInsert, records.Count - offset);
            await using var command = _CreateCommand(
                connection,
                transaction,
                _insertSql.GetOrAdd(rowCount, _BuildInsertSql)
            );

            for (var rowIndex = 0; rowIndex < rowCount; rowIndex++)
            {
                _AddInsertParameters(command, records[offset + rowIndex], rowIndex);
            }

            await RelationalSqlCancellation
                .ObserveAsync(command.ExecuteNonQueryAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public Task DeleteAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken)
    {
        return DeleteManyAsync([permissionGrant], cancellationToken);
    }

    public Task DeleteManyAsync(
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken = default
    )
    {
        return permissionGrants.Count == 0
            ? Task.CompletedTask
            : _SaveAsync([], _OwnedBy(_GetTenantId(), permissionGrants), cancellationToken);
    }

    public async Task DeleteManyEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        var owned = permissionGrants.Count == 0 ? [] : _OwnedBy(_GetTenantId(), permissionGrants);
        _EnsureScopesFit(owned);
        var (connection, transaction) = _Enlist(unitOfWork);

        if (owned.Count == 0)
        {
            return;
        }

        _PreventRetryWhenObserved(unitOfWork);
        await _HoldAsync(connection, transaction, _Scopes(owned), cancellationToken).ConfigureAwait(false);
        await _DeleteAsync(connection, transaction, owned, cancellationToken).ConfigureAwait(false);
    }

    public Task SaveAsync(
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        var records = _Materialize(inserted, cancellationToken);
        var owned = deleted.Count == 0 ? [] : _OwnedBy(_GetTenantId(), deleted);

        return _SaveAsync(records, owned, cancellationToken);
    }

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
        var tenantId = _ValidateReadScope(providerName, providerKey);
        var records = _Materialize(inserted, cancellationToken);
        var owned = _OwnedBy(tenantId, deleted);
        var (sql, bind) = _ByNames(names, providerName, providerKey, tenantId);

        return await RelationalVersionedWrite
            .ExecuteAsync(
                async (attempt, _) =>
                {
                    await using var connection = options.CreateConnection(_dialect);
                    if (connection.RequiresAutonomousThreadPoolDetach)
                    {
                        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                    }

                    await RelationalSqlCancellation
                        .ObserveAsync(
                            connection.OpenAutonomousOnCurrentThreadAsync(cancellationToken),
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    // Not a snapshot level: the scope row makes a competing save wait, and at read committed the waiting
                    // save then reads what the other one committed instead of failing.
                    await using var transaction = await RelationalSqlCancellation
                        .ObserveAsync(
                            connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken),
                            cancellationToken
                        )
                        .ConfigureAwait(false);

                    // An unchanged save writes nothing, so it does not hold the scope either.
                    var resultVersion = await _SaveGroupAsync(
                            connection,
                            transaction,
                            names,
                            providerName,
                            providerKey,
                            tenantId,
                            expectedVersion,
                            records,
                            owned,
                            holdScope: records.Count != 0 || owned.Count != 0,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    attempt.BeginCommit(resultVersion);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return resultVersion;
                },
                async ct =>
                    PermissionGrantVersion.Compute(
                        providerName,
                        providerKey,
                        tenantId,
                        names,
                        await _ReadAsync(sql, bind, ct).ConfigureAwait(false)
                    ),
                expectedVersion,
                _VersionConflictMessage,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        var tenantId = _ValidateReadScope(providerName, providerKey);
        var records = _Materialize(inserted, cancellationToken);
        var owned = _OwnedBy(tenantId, deleted);
        _EnsureScopeFits(tenantId, providerName, providerKey);

        // Even an unchanged save prevents a replay: one that does not run the caller's code again would skip the
        // version check.
        var (connection, transaction) = _EnlistWrite(unitOfWork);

        // Held even when nothing changes, because the unit's other writes rely on the version until it commits.
        return await _SaveGroupAsync(
                connection,
                transaction,
                names,
                providerName,
                providerKey,
                tenantId,
                expectedVersion,
                records,
                owned,
                holdScope: true,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Checks the group's version, writes the changes, and returns the version they leave. With
    /// <paramref name="holdScope"/>, no other write to the group's scope can come between the check and the end of the
    /// transaction, whatever its isolation level.
    /// </summary>
    private async Task<string> _SaveGroupAsync(
        DbConnection connection,
        DbTransaction transaction,
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        string? tenantId,
        string expectedVersion,
        List<PermissionGrantRecord> inserted,
        List<PermissionGrantRecord> deleted,
        bool holdScope,
        CancellationToken cancellationToken
    )
    {
        var (sql, bind) = _ByNames(names, providerName, providerKey, tenantId);

        if (holdScope)
        {
            // Before the read, so at read committed the read sees what the transaction it waited for committed.
            await _HoldAsync(connection, transaction, [_Scope(tenantId, providerName, providerKey)], cancellationToken)
                .ConfigureAwait(false);
        }

        var current = await _ReadAsync(connection, transaction, sql, bind, cancellationToken).ConfigureAwait(false);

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

        // The delete runs first because a replacement reuses the deleted row's unique key.
        await _DeleteAsync(connection, transaction, deleted, cancellationToken).ConfigureAwait(false);
        await _InsertAsync(connection, transaction, inserted, cancellationToken).ConfigureAwait(false);

        return PermissionGrantVersion.Compute(
            providerName,
            providerKey,
            tenantId,
            names,
            await _ReadAsync(connection, transaction, sql, bind, cancellationToken).ConfigureAwait(false)
        );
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

        await using var connection = options.CreateConnection(_dialect);
        if (connection.RequiresAutonomousThreadPoolDetach)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }

        await RelationalSqlCancellation
            .ObserveAsync(connection.OpenAutonomousOnCurrentThreadAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await RelationalSqlCancellation
            .ObserveAsync(connection.BeginTransactionAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        await _HoldAsync(connection, transaction, _Scopes(inserted.Concat(deleted)), cancellationToken)
            .ConfigureAwait(false);

        // The delete runs first because a replacement reuses the deleted row's unique key.
        await _DeleteAsync(connection, transaction, deleted, cancellationToken).ConfigureAwait(false);
        await _InsertAsync(connection, transaction, inserted, cancellationToken).ConfigureAwait(false);

        // Disposing an uncommitted transaction rolls it back, so a failing insert restores the deleted rows.
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes every other write to the scopes wait until the transaction ends. It must be the first statement of each
    /// write, because a write that skips it can change a group a versioned save has already checked.
    /// </summary>
    private Task _HoldAsync(
        DbConnection connection,
        DbTransaction transaction,
        IEnumerable<string?[]> scopes,
        CancellationToken cancellationToken
    )
    {
        return RelationalSqlCancellation.ObserveAsync(
            SqlScopeHold.TakeAsync(
                _dialect,
                connection,
                transaction,
                tables.Scopes,
                _scopeKey,
                tables.Column("Revision"),
                scopes,
                options.CommandTimeoutSeconds,
                cancellationToken
            ),
            cancellationToken
        );
    }

    private IEnumerable<string?[]> _Scopes(IEnumerable<PermissionGrantRecord> records)
    {
        return records.Select(x => _Scope(x.TenantId, x.ProviderName, x.ProviderKey));
    }

    private string?[] _Scope(string? tenantId, string providerName, string providerKey)
    {
        _EnsureScopeFits(tenantId, providerName, providerKey);

        return [tenantId, providerName, providerKey];
    }

    /// <summary>
    /// Refuses the records before a caller's unit is marked as one that cannot be replayed, which building their scopes
    /// is too late for.
    /// </summary>
    private void _EnsureScopesFit(List<PermissionGrantRecord> records)
    {
        foreach (var record in records)
        {
            _EnsureScopeFits(record.TenantId, record.ProviderName, record.ProviderKey);
        }
    }

    /// <summary>
    /// Refuses a value its column cannot hold, before the first statement of the write, so a caller's transaction stays
    /// usable and the message names the option to raise.
    /// </summary>
    private void _EnsureScopeFits(string? tenantId, string providerName, string providerKey)
    {
        var names = PermissionsStorageOptionsRules.ScopeLengthOptions;
        RelationalColumnLength.EnsureFits(tenantId ?? "", _lengths.PermissionGrantsTenantIdMaxLength, names[0]);
        RelationalColumnLength.EnsureFits(providerName, _lengths.PermissionGrantsProviderNameMaxLength, names[1]);
        RelationalColumnLength.EnsureFits(providerKey, _lengths.PermissionGrantsProviderKeyMaxLength, names[2]);
    }

    /// <summary>
    /// The records of one tenant only. The delete matches the tenant as well; this keeps it from holding another tenant's
    /// scope, whose writers would then wait for a delete that changes nothing of theirs.
    /// </summary>
    private static List<PermissionGrantRecord> _OwnedBy(string? tenantId, IEnumerable<PermissionGrantRecord> records)
    {
        return [.. records.Where(x => string.Equals(x.TenantId, tenantId, StringComparison.Ordinal))];
    }

    /// <summary>Deletes the records, which all belong to one tenant.</summary>
    private async Task _DeleteAsync(
        DbConnection connection,
        DbTransaction transaction,
        List<PermissionGrantRecord> records,
        CancellationToken cancellationToken
    )
    {
        if (records.Count == 0)
        {
            return;
        }

        var sql =
            $"DELETE FROM {tables.Grants} WHERE {_dialect.InList(_id, "Ids", SqlColumnType.Guid)} AND {_byTenant};";

        await using var command = _CreateCommand(connection, transaction, sql);
        _dialect.AddListParameter(command, "Ids", SqlColumnType.Guid, records.ConvertAll(x => x.Id));
        _AddTenant(command, records[0].TenantId);
        await RelationalSqlCancellation
            .ObserveAsync(command.ExecuteNonQueryAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);
    }

    private (DbConnection Connection, DbTransaction Transaction) _Enlist(IUnitOfWork unitOfWork)
    {
        var enlisted = RelationalEnlistment.RequireLive(
            Argument.IsNotNull(unitOfWork),
            _dialect.ConnectionType,
            _dialect.TransactionType,
            _Owner,
            _Operation
        );

        RelationalEnlistment.RequireSameDatabase(
            unitOfWork,
            this,
            static repository => repository._CreateConfiguredConnection(),
            enlisted.Connection,
            _Owner,
            _Operation
        );

        return enlisted;
    }

    private DbConnection _CreateConfiguredConnection() => options.CreateConnection(_dialect);

    private (DbConnection Connection, DbTransaction Transaction) _EnlistWrite(IUnitOfWork unitOfWork)
    {
        var enlisted = _Enlist(unitOfWork);
        _PreventRetryWhenObserved(unitOfWork);

        return enlisted;
    }

    private static void _PreventRetryWhenObserved(IUnitOfWork unitOfWork)
    {
        // A raw write is not in the owner's change tracker, so an observed unit's owner (the EF save pipeline) cannot
        // restore it on replay; only an owned unit re-runs the caller's block, which writes it again. Marked after the
        // checks passed, so a refused call leaves the unit replayable.
        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }
    }

    private string? _ValidateReadScope(string providerName, string providerKey) =>
        PermissionGrantScopeValidation.ValidateReadScope(
            providerName,
            providerKey,
            services.GetService<ICurrentTenant>()?.Id
        );

    private string? _ValidateProviderKeysScope(string providerName, IReadOnlyCollection<string> providerKeys) =>
        PermissionGrantScopeValidation.ValidateProviderKeysScope(
            providerName,
            providerKeys,
            services.GetService<ICurrentTenant>()?.Id
        );

    private string? _ValidatePrefixScope(string providerName, string providerKeyPrefix) =>
        PermissionGrantScopeValidation.ValidatePrefixScope(
            providerName,
            providerKeyPrefix,
            services.GetService<ICurrentTenant>()?.Id
        );

    private (string Sql, Action<DbCommand> Bind) _ByProviderKeys(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        string? tenantId
    )
    {
        var keyList = SqlColumnType.LookupText(_lengths.PermissionGrantsProviderKeyMaxLength, providerKeys);
        var providerKeyColumn = tables.Column("ProviderKey");
        var sql =
            $"{_select} WHERE {tables.Column("ProviderName")} = @ProviderName"
            + $" AND {_dialect.InList(providerKeyColumn, "ProviderKeys", keyList)}"
            + $" AND {_byTenant};";

        return (sql, command =>
        {
            _dialect.AddListParameter(command, "ProviderKeys", keyList, providerKeys);
            _AddFilter(command, "ProviderName", _lengths.PermissionGrantsProviderNameMaxLength, providerName);
            _AddTenant(command, tenantId);
        });
    }

    private (string Sql, Action<DbCommand> Bind) _ByProviderKeyPrefix(
        string providerName,
        string providerKeyPrefix,
        string? tenantId
    )
    {
        var sql =
            $"{_select} WHERE {tables.Column("ProviderName")} = @ProviderName"
            + $" AND {_dialect.StartsWithOrdinal(tables.Column("ProviderKey"), "ProviderKeyPrefix")}"
            + $" AND {_byTenant};";

        return (sql, command =>
        {
            _AddFilter(command, "ProviderName", _lengths.PermissionGrantsProviderNameMaxLength, providerName);
            _AddFilter(command, "ProviderKeyPrefix", _lengths.PermissionGrantsProviderKeyMaxLength, providerKeyPrefix);
            _AddTenant(command, tenantId);
        });
    }

    private string? _GetTenantId() =>
        PermissionGrantScopeValidation.ValidateTenantId(services.GetService<ICurrentTenant>()?.Id);

    private void _AddScope(DbCommand command, string providerName, string providerKey, string? tenantId)
    {
        _AddFilter(command, "ProviderName", _lengths.PermissionGrantsProviderNameMaxLength, providerName);
        _AddFilter(command, "ProviderKey", _lengths.PermissionGrantsProviderKeyMaxLength, providerKey);
        _AddTenant(command, tenantId);
    }

    private void _AddTenant(DbCommand command, string? tenantId)
    {
        _AddFilter(command, "TenantId", _lengths.PermissionGrantsTenantIdMaxLength, tenantId);
    }

    private void _AddInsertParameters(DbCommand command, PermissionGrantRecord permissionGrant, int rowIndex)
    {
        _dialect.AddParameter(command, _ParameterName("Id", rowIndex), SqlColumnType.Guid, permissionGrant.Id);
        _dialect.AddParameter(command, _ParameterName("Name", rowIndex), _Written, permissionGrant.Name);
        _dialect.AddParameter(
            command,
            _ParameterName("ProviderName", rowIndex),
            _Written,
            permissionGrant.ProviderName
        );
        _dialect.AddParameter(command, _ParameterName("ProviderKey", rowIndex), _Written, permissionGrant.ProviderKey);
        _dialect.AddParameter(command, _ParameterName("TenantId", rowIndex), _Written, permissionGrant.TenantId);
        _dialect.AddParameter(
            command,
            _ParameterName("IsGranted", rowIndex),
            SqlColumnType.Boolean,
            permissionGrant.IsGranted
        );
        // A caller-supplied CreatedAt is kept; only a default one is stamped now. Grants are insert-only (revocation
        // deletes then re-inserts), so UpdatedAt is never written here.
        _dialect.AddParameter(
            command,
            _ParameterName("CreatedAt", rowIndex),
            SqlColumnType.Timestamp,
            permissionGrant.CreatedAt == default ? timeProvider.GetUtcNow() : permissionGrant.CreatedAt
        );
    }

    private (string Sql, Action<DbCommand> Bind) _ByNames(
        IReadOnlyCollection<string> names,
        string providerName,
        string providerKey,
        string? tenantId
    )
    {
        var nameList = SqlColumnType.LookupText(_lengths.PermissionGrantsNameMaxLength, names);

        var sql = $"{_select} WHERE {_dialect.InList(_name, "Names", nameList)} AND {_byScope} AND {_byTenant};";

        return (sql, command =>
        {
            _dialect.AddListParameter(command, "Names", nameList, names);
            _AddScope(command, providerName, providerKey, tenantId);
        });
    }

    private (string Sql, Action<DbCommand> Bind) _ByNamesAndProviderKeys(
        IReadOnlyCollection<string> names,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        string? tenantId
    )
    {
        var nameList = SqlColumnType.LookupText(_lengths.PermissionGrantsNameMaxLength, names);
        var keyList = SqlColumnType.LookupText(_lengths.PermissionGrantsProviderKeyMaxLength, providerKeys);

        var providerKeyColumn = tables.Column("ProviderKey");
        var sql =
            $"{_select} WHERE {_dialect.InList(_name, "Names", nameList)}"
            + $" AND {tables.Column("ProviderName")} = @ProviderName"
            + $" AND {_dialect.InList(providerKeyColumn, "ProviderKeys", keyList)}"
            + $" AND {_byTenant};";

        return (sql, command =>
        {
            _dialect.AddListParameter(command, "Names", nameList, names);
            _dialect.AddListParameter(command, "ProviderKeys", keyList, providerKeys);
            _AddFilter(command, "ProviderName", _lengths.PermissionGrantsProviderNameMaxLength, providerName);
            _AddTenant(command, tenantId);
        });
    }

    private async Task<List<PermissionGrantRecord>> _ReadAsync(
        string sql,
        Action<DbCommand> bind,
        CancellationToken cancellationToken
    )
    {
        await using var connection = options.CreateConnection(_dialect);
        if (connection.RequiresAutonomousThreadPoolDetach)
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }

        await RelationalSqlCancellation
            .ObserveAsync(connection.OpenAutonomousOnCurrentThreadAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        return await _ReadAsync(connection, transaction: null, sql, bind, cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<PermissionGrantRecord>> _ReadAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        Action<DbCommand> bind,
        CancellationToken cancellationToken
    )
    {
        var result = new List<PermissionGrantRecord>();
        await using var command = _CreateCommand(connection, transaction, sql);
        bind(command);
        await using var reader = await RelationalSqlCancellation
            .ObserveAsync(command.ExecuteReaderAsync(cancellationToken), cancellationToken)
            .ConfigureAwait(false);

        while (
            await RelationalSqlCancellation
                .ObserveAsync(reader.ReadAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false)
        )
        {
            result.Add(
                PermissionGrantRecord.FromStorage(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetBoolean(5),
                    await RelationalSqlCancellation
                        .ObserveAsync(reader.IsDBNullAsync(4, cancellationToken), cancellationToken)
                        .ConfigureAwait(false)
                        ? null
                        : reader.GetString(4),
                    await RelationalSqlCancellation
                        .ObserveAsync(
                            reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken),
                            cancellationToken
                        )
                        .ConfigureAwait(false),
                    await RelationalSqlCancellation
                        .ObserveAsync(reader.IsDBNullAsync(7, cancellationToken), cancellationToken)
                        .ConfigureAwait(false)
                        ? null
                        : await RelationalSqlCancellation
                            .ObserveAsync(
                                reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken),
                                cancellationToken
                            )
                            .ConfigureAwait(false)
                )
            );
        }

        return result;
    }

    private void _AddFilter(DbCommand command, string parameter, int maxLength, string? value)
    {
        _dialect.AddParameter(command, parameter, SqlColumnType.LookupText(maxLength, value), value);
    }

    private DbCommand _CreateCommand(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = options.CommandTimeoutSeconds;

        return command;
    }

    private string _BuildInsertSql(int rowCount)
    {
        var builder = new StringBuilder(192 + (rowCount * 144))
            .Append("INSERT INTO ")
            .Append(tables.Grants)
            .Append(" (")
            .AppendJoin(", ", _InsertColumns.Select(tables.Column))
            .Append(") VALUES ");

        for (var rowIndex = 0; rowIndex < rowCount; rowIndex++)
        {
            builder
                .Append(rowIndex > 0 ? ", (" : "(")
                .AppendJoin(", ", _InsertColumns.Select(column => "@" + _ParameterName(column, rowIndex)))
                .Append(')');
        }

        return builder.Append(';').ToString();
    }

    private static string _BuildSelect(RelationalPermissionsTables t)
    {
        string[] columns =
        [
            "Id",
            "Name",
            "ProviderName",
            "ProviderKey",
            "TenantId",
            "IsGranted",
            "CreatedAt",
            "UpdatedAt",
        ];

        return $"SELECT {string.Join(", ", columns.Select(t.Column))} FROM {t.Grants}";
    }

    // Null-safe on both engines: a null tenant matches only the host's rows.
    private static string _BuildByTenant(RelationalPermissionsTables t)
    {
        var tenantId = t.Column("TenantId");

        return $"(({tenantId} IS NULL AND @TenantId IS NULL) OR {tenantId} = @TenantId)";
    }

    private static List<PermissionGrantRecord> _Materialize(
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    ) => PermissionGrantScopeValidation.Materialize(permissionGrants, cancellationToken);

    private static string _ParameterName(string name, int rowIndex)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{name}_{rowIndex}");
    }
}
#pragma warning restore CA2100
