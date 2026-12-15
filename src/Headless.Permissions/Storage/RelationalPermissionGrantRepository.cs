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
        "A permission grant write joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (BeginAsync or RunAsync) to keep the save replayable.";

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
        Argument.IsPortableKey(providerName);
        var tenantId = _GetTenantId();

        foreach (var providerKey in providerKeys)
        {
            Argument.IsPortableKey(providerKey, paramName: nameof(providerKeys));
        }

        if (names.Count == 0 || providerKeys.Count == 0)
        {
            return Task.FromResult(new List<PermissionGrantRecord>());
        }

        var nameList = SqlColumnType.LookupText(_lengths.PermissionGrantsNameMaxLength, names);
        var keyList = SqlColumnType.LookupText(_lengths.PermissionGrantsProviderKeyMaxLength, providerKeys);

        var providerKeyColumn = tables.Column("ProviderKey");
        var sql =
            $"{_select} WHERE {_dialect.InList(_name, "Names", nameList)}"
            + $" AND {tables.Column("ProviderName")} = @ProviderName"
            + $" AND {_dialect.InList(providerKeyColumn, "ProviderKeys", keyList)}"
            + $" AND {_byTenant};";

        return _ReadAsync(
            sql,
            command =>
            {
                _dialect.AddListParameter(command, "Names", nameList, names);
                _dialect.AddListParameter(command, "ProviderKeys", keyList, providerKeys);
                _AddFilter(command, "ProviderName", _lengths.PermissionGrantsProviderNameMaxLength, providerName);
                _AddTenant(command, tenantId);
            },
            cancellationToken
        );
    }

    public Task InsertAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken = default)
    {
        return InsertManyAsync([permissionGrant], cancellationToken);
    }

    public async Task InsertManyAsync(
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken = default
    )
    {
        var records = _Materialize(permissionGrants, cancellationToken);

        if (records.Count == 0)
        {
            return;
        }

        await using var connection = _dialect.CreateConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await _InsertAsync(connection, transaction, records, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task InsertManyEnlistedAsync(
        IUnitOfWork unitOfWork,
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        var records = _Materialize(permissionGrants, cancellationToken);
        var (connection, transaction) = _EnlistWrite(unitOfWork);

        if (records.Count == 0)
        {
            return;
        }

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

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public Task DeleteAsync(PermissionGrantRecord permissionGrant, CancellationToken cancellationToken)
    {
        return DeleteManyAsync([permissionGrant], cancellationToken);
    }

    public async Task DeleteManyAsync(
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken = default
    )
    {
        if (permissionGrants.Count == 0)
        {
            return;
        }

        var tenantId = _GetTenantId();
        await using var connection = _dialect.CreateConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await _DeleteAsync(connection, transaction: null, permissionGrants, tenantId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DeleteManyEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        var tenantId = permissionGrants.Count == 0 ? null : _GetTenantId();
        var (connection, transaction) = _EnlistWrite(unitOfWork);

        if (permissionGrants.Count == 0)
        {
            return;
        }

        await _DeleteAsync(connection, transaction, permissionGrants, tenantId, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task SaveAsync(
        IReadOnlyCollection<PermissionGrantRecord> inserted,
        IReadOnlyCollection<PermissionGrantRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        var records = _Materialize(inserted, cancellationToken);

        if (records.Count == 0 && deleted.Count == 0)
        {
            return;
        }

        var tenantId = deleted.Count == 0 ? null : _GetTenantId();
        await using var connection = _dialect.CreateConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        // The delete runs first because a replacement reuses the deleted row's unique key.
        if (deleted.Count > 0)
        {
            await _DeleteAsync(connection, transaction, deleted, tenantId, cancellationToken).ConfigureAwait(false);
        }

        if (records.Count > 0)
        {
            await _InsertAsync(connection, transaction, records, cancellationToken).ConfigureAwait(false);
        }

        // Disposing an uncommitted transaction rolls it back, so a failing insert restores the deleted rows.
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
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
        Argument.IsNotNull(expectedVersion);
        var tenantId = _ValidateReadScope(providerName, providerKey);
        var records = _Materialize(inserted, cancellationToken);
        var (sql, bind) = _ByNames(names, providerName, providerKey, tenantId);

        return await RelationalVersionedWrite
            .ExecuteAsync(
                async (attempt, _) =>
                {
                    await using var connection = _dialect.CreateConnection(options.ConnectionString);
                    await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

                    // Serializable, so the group read below holds until the commit: a concurrent insert of a name that was absent
                    // here fails one of the two transactions instead of letting both commit against the same version.
                    await using var transaction = await connection
                        .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                        .ConfigureAwait(false);

                    var current = await _ReadAsync(connection, transaction, sql, bind, cancellationToken)
                        .ConfigureAwait(false);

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

                    // The delete runs first because a replacement reuses the deleted row's unique key.
                    if (deleted.Count > 0)
                    {
                        await _DeleteAsync(connection, transaction, deleted, tenantId, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (records.Count > 0)
                    {
                        await _InsertAsync(connection, transaction, records, cancellationToken).ConfigureAwait(false);
                    }

                    var resultVersion = PermissionGrantVersion.Compute(
                        providerName,
                        providerKey,
                        tenantId,
                        names,
                        await _ReadAsync(connection, transaction, sql, bind, cancellationToken).ConfigureAwait(false)
                    );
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

    private async Task _DeleteAsync(
        DbConnection connection,
        DbTransaction? transaction,
        IReadOnlyCollection<PermissionGrantRecord> permissionGrants,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        var sql =
            $"DELETE FROM {tables.Grants} WHERE {_dialect.InList(_id, "Ids", SqlColumnType.Guid)} AND {_byTenant};";

        await using var command = _CreateCommand(connection, transaction, sql);
        _dialect.AddListParameter(command, "Ids", SqlColumnType.Guid, permissionGrants.Select(x => x.Id).ToList());
        _AddTenant(command, tenantId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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

    private DbConnection _CreateConfiguredConnection() => _dialect.CreateConnection(options.ConnectionString);

    private (DbConnection Connection, DbTransaction Transaction) _EnlistWrite(IUnitOfWork unitOfWork)
    {
        var enlisted = _Enlist(unitOfWork);

        // A raw write is not in the owner's change tracker, so an observed unit's owner (the EF save pipeline) cannot
        // restore it on replay; only an owned unit re-runs the caller's block, which writes it again. Marked after the
        // checks passed, so a refused call leaves the unit replayable.
        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }

        return enlisted;
    }

    private string? _ValidateReadScope(string providerName, string providerKey)
    {
        Argument.IsPortableKey(providerName);
        Argument.IsPortableKey(providerKey);

        return _GetTenantId();
    }

    private string? _ValidateProviderKeysScope(string providerName, IReadOnlyCollection<string> providerKeys)
    {
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKeys);

        foreach (var providerKey in providerKeys)
        {
            Argument.IsNotNullOrEmpty(providerKey, paramName: nameof(providerKeys));
            Argument.IsPortableKey(providerKey, paramName: nameof(providerKeys));
        }

        return _GetTenantId();
    }

    private string? _ValidatePrefixScope(string providerName, string providerKeyPrefix)
    {
        Argument.IsPortableKey(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);

        return _GetTenantId();
    }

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

        return (
            sql,
            command =>
            {
                _dialect.AddListParameter(command, "ProviderKeys", keyList, providerKeys);
                _AddFilter(command, "ProviderName", _lengths.PermissionGrantsProviderNameMaxLength, providerName);
                _AddTenant(command, tenantId);
            }
        );
    }

    private (string Sql, Action<DbCommand> Bind) _ByProviderKeyPrefix(
        string providerName,
        string providerKeyPrefix,
        string? tenantId
    )
    {
        // Plain LIKE (not ILIKE), matching the exact ProviderKey comparison semantics on each engine.
        var pattern = SqlLikePattern.StartsWith(providerKeyPrefix);
        var sql =
            $"{_select} WHERE {tables.Column("ProviderName")} = @ProviderName"
            + $" AND {tables.Column("ProviderKey")} LIKE @ProviderKeyPrefix ESCAPE '{SqlLikePattern.EscapeCharacter}'"
            + $" AND {_byTenant};";

        return (
            sql,
            command =>
            {
                _AddFilter(command, "ProviderName", _lengths.PermissionGrantsProviderNameMaxLength, providerName);
                _AddFilter(command, "ProviderKeyPrefix", _lengths.PermissionGrantsProviderKeyMaxLength, pattern);
                _AddTenant(command, tenantId);
            }
        );
    }

    private string? _GetTenantId() =>
        Argument.IsPortableKey(services.GetService<ICurrentTenant>()?.Id, paramName: "tenantId");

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

        return (
            sql,
            command =>
            {
                _dialect.AddListParameter(command, "Names", nameList, names);
                _AddScope(command, providerName, providerKey, tenantId);
            }
        );
    }

    private async Task<List<PermissionGrantRecord>> _ReadAsync(
        string sql,
        Action<DbCommand> bind,
        CancellationToken cancellationToken
    )
    {
        await using var connection = _dialect.CreateConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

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
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(
                PermissionGrantRecord.FromStorage(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetBoolean(5),
                    await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4),
                    await reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken).ConfigureAwait(false),
                    await reader.IsDBNullAsync(7, cancellationToken).ConfigureAwait(false)
                        ? null
                        : await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken).ConfigureAwait(false)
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
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var records = permissionGrants.TryGetNonEnumeratedCount(out var count)
            ? new List<PermissionGrantRecord>(count)
            : [];

        foreach (var permissionGrant in permissionGrants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Argument.IsPortableKey(permissionGrant.ProviderName);
            Argument.IsPortableKey(permissionGrant.ProviderKey);
            Argument.IsPortableKey(permissionGrant.TenantId);
            records.Add(permissionGrant);
        }

        return records;
    }

    private static string _ParameterName(string name, int rowIndex)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{name}_{rowIndex}");
    }
}
#pragma warning restore CA2100
