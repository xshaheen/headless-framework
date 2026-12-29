// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Headless.Checks;
using Headless.Sql;
using Headless.UnitOfWork;

namespace Headless.Settings;

/// <summary>
/// The relational <see cref="ISettingValueRecordRepository"/>, written once over <see cref="ISqlDialect"/>. Batched
/// operations bind the whole list as one parameter, so the statement text does not grow with the list. The enlisted
/// members run the same statements on a caller's unit-of-work connection and transaction instead of their own.
/// </summary>
#pragma warning disable CA2100 // SQL text interpolates only validated schema and table identifiers; values are parameters.
internal sealed class RelationalSettingValueRecordRepository(
    RelationalSettingsTables tables,
    RelationalSettingsOptions options,
    TimeProvider timeProvider
) : ISettingValueRecordRepository
{
    private const string _ReplayPreventedReason =
        "A setting write joined a unit of work that the EF save pipeline observes, and that save replays without re-running the code that wrote it. Write it from code that owns its unit (a RunAsync block) to keep the save replayable.";

    private const string _VersionConflictMessage = "The setting values changed after the version was read.";

    // Written text is unbounded: a parameter sized to the column would silently truncate an over-long value, where the
    // column must reject it.
    private static readonly SqlColumnType _Written = SqlColumnType.Text(-1);

    private const string _Owner = "the relational settings storage";
    private const string _Operation = "setting value";

    /// <summary>
    /// Keeps multi-row inserts bounded for predictable parse and lock duration: 100 rows use 600 parameters, well
    /// below SQL Server's 2,100-parameter ceiling.
    /// </summary>
    private const int _MaxRowsPerInsert = 100;

    /// <summary>
    /// Keeps update batches bounded below SQL Server's 2,100-parameter ceiling: 500 statements use 1,500 parameters.
    /// </summary>
    private const int _MaxRowsPerUpdate = 500;

    private static readonly string[] _InsertColumns =
    [
        "Id",
        "Name",
        "Value",
        "ProviderName",
        "ProviderKey",
        "CreatedAt",
    ];

    private readonly ISqlDialect _dialect = tables.Dialect;

    /// <summary>Read per statement, so a lookup parameter is sized to the column the options configured.</summary>
    private readonly SettingsStorageOptions _lengths = tables.Options;
    private readonly string _select = _BuildSelect(tables);
    private readonly string _byScope = _BuildByScope(tables);
    private readonly string _name = tables.Column("Name");
    private readonly string _providerName = tables.Column("ProviderName");
    private readonly string _providerKey = tables.Column("ProviderKey");
    private readonly ConcurrentDictionary<int, string> _insertSql = new();
    private readonly string _update = _BuildUpdate(tables);

    private readonly string _delete =
        $"DELETE FROM {tables.Values} WHERE {tables.Dialect.InList(tables.Column("Id"), "Ids", SqlColumnType.Guid)};";

    /// <inheritdoc/>
    public async Task<SettingValueRecord?> FindAsync(
        string name,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        SettingValueScopeValidation.ValidateName(name);
        _ValidateScope(providerName, providerKey);

        // The unique indexes allow one row per scope; the order picks the same one if a schema lacks them.
        var sql = $"{_select} WHERE {_name} = @Name AND {_byScope} ORDER BY {tables.Column("Id")};";

        var rows = await _ReadAsync(
                sql,
                command =>
                {
                    _AddFilter(command, "Name", _lengths.SettingValuesNameMaxLength, name);
                    _AddScope(command, providerName, providerKey);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return rows is [var row, ..] ? row : null;
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> FindAllAsync(
        string name,
        string? providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        SettingValueScopeValidation.ValidateName(name);
        _ValidateScope(providerName, providerKey);

        var filters = new List<string>(3) { $"{_name} = @Name" };

        if (providerName is not null)
        {
            filters.Add($"{_providerName} = @ProviderName");
        }

        if (providerKey is not null)
        {
            filters.Add($"{_providerKey} = @ProviderKey");
        }

        var sql = $"{_select} WHERE {string.Join(" AND ", filters)};";

        return _ReadAsync(
            sql,
            command =>
            {
                _AddFilter(command, "Name", _lengths.SettingValuesNameMaxLength, name);

                if (providerName is not null)
                {
                    _AddFilter(command, "ProviderName", _lengths.SettingValuesProviderNameMaxLength, providerName);
                }

                if (providerKey is not null)
                {
                    _AddFilter(command, "ProviderKey", _lengths.SettingValuesProviderKeyMaxLength, providerKey);
                }
            },
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> GetListAsync(
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        SettingValueScopeValidation.ValidateNames(names);
        _ValidateScope(providerName, providerKey);

        if (names.Count == 0)
        {
            return Task.FromResult(new List<SettingValueRecord>());
        }

        var (sql, bind) = _ByNames(names, providerName, providerKey);

        return _ReadAsync(sql, bind, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        HashSet<string> names,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        SettingValueScopeValidation.ValidateNames(names);
        _ValidateScope(providerName, providerKey);

        var (connection, transaction) = _Enlist(unitOfWork);

        if (names.Count == 0)
        {
            return Task.FromResult(new List<SettingValueRecord>());
        }

        var (sql, bind) = _ByNames(names, providerName, providerKey);

        return _ReadAsync(connection, transaction, sql, bind, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        _ValidateScope(providerName, providerKey);

        var (connection, transaction) = _Enlist(unitOfWork);

        return _ReadAsync(
            connection,
            transaction,
            $"{_select} WHERE {_byScope};",
            command => _AddScope(command, providerName, providerKey),
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> GetListAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        _ValidateScope(providerName, providerKey);

        return _ReadAsync(
            $"{_select} WHERE {_byScope};",
            command => _AddScope(command, providerName, providerKey),
            cancellationToken
        );
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> GetListAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        SettingValueScopeValidation.ValidateProviderKeysScope(providerName, providerKeys);

        if (providerKeys.Count == 0)
        {
            return Task.FromResult(new List<SettingValueRecord>());
        }

        var (sql, bind) = _ByProviderKeys(providerName, providerKeys);

        return _ReadAsync(sql, bind, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> GetListEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        SettingValueScopeValidation.ValidateProviderKeysScope(providerName, providerKeys);

        var (connection, transaction) = _Enlist(unitOfWork);

        if (providerKeys.Count == 0)
        {
            return Task.FromResult(new List<SettingValueRecord>());
        }

        var (sql, bind) = _ByProviderKeys(providerName, providerKeys);

        return _ReadAsync(connection, transaction, sql, bind, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> GetListByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        SettingValueScopeValidation.ValidatePrefixScope(providerName, providerKeyPrefix);

        var (sql, bind) = _ByProviderKeyPrefix(providerName, providerKeyPrefix);

        return _ReadAsync(sql, bind, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<List<SettingValueRecord>> GetListByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        SettingValueScopeValidation.ValidatePrefixScope(providerName, providerKeyPrefix);

        var (connection, transaction) = _Enlist(unitOfWork);
        var (sql, bind) = _ByProviderKeyPrefix(providerName, providerKeyPrefix);

        return _ReadAsync(connection, transaction, sql, bind, cancellationToken);
    }

    /// <inheritdoc/>
    public Task InsertAsync(SettingValueRecord setting, CancellationToken cancellationToken = default)
    {
        return _SaveAsync([setting], [], [], cancellationToken);
    }

    /// <inheritdoc/>
    public Task UpdateAsync(SettingValueRecord setting, CancellationToken cancellationToken = default)
    {
        return _SaveAsync([], [setting], [], cancellationToken);
    }

    /// <inheritdoc/>
    public Task DeleteAsync(
        IReadOnlyCollection<SettingValueRecord> settings,
        CancellationToken cancellationToken = default
    )
    {
        return _SaveAsync([], [], settings, cancellationToken);
    }

    /// <inheritdoc/>
    public Task SaveAsync(
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken = default
    )
    {
        return _SaveAsync(inserted, updated, deleted, cancellationToken);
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
        _ValidateScope(providerName, providerKey);
        _ValidateInsertedScopes(inserted);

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
                            expectedVersion,
                            inserted,
                            updated,
                            deleted,
                            holdScope: inserted.Count != 0 || updated.Count != 0 || deleted.Count != 0,
                            cancellationToken
                        )
                        .ConfigureAwait(false);
                    attempt.BeginCommit(resultVersion);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return resultVersion;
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
    }

    /// <inheritdoc/>
    public async Task SaveEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken
    )
    {
        _ValidateInsertedScopes(inserted);
        _EnsureScopesFit(inserted);
        _EnsureScopesFit(updated);
        _EnsureScopesFit(deleted);

        var (connection, transaction) = _Enlist(unitOfWork);

        if (inserted.Count == 0 && updated.Count == 0 && deleted.Count == 0)
        {
            return;
        }

        // A raw write is not in the owner's change tracker, so an observed unit's owner (the EF save pipeline) cannot
        // restore it on replay; only an owned unit re-runs the caller's block, which writes it again. Marked after the
        // checks passed, so a refused call leaves the unit replayable.
        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }

        await _HoldAsync(connection, transaction, _Scopes(inserted, updated, deleted), cancellationToken)
            .ConfigureAwait(false);
        await _WriteAsync(connection, transaction, inserted, updated, deleted, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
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
        _ValidateScope(providerName, providerKey);
        _ValidateInsertedScopes(inserted);
        _EnsureScopeFits(providerName, providerKey);

        var (connection, transaction) = _Enlist(unitOfWork);

        // Even an unchanged save: a replay that does not run the caller's code again would skip the version check.
        if (unitOfWork.Resource is { IsOwned: false })
        {
            unitOfWork.PreventRetry(_ReplayPreventedReason);
        }

        // Held even when nothing changes, because the unit's other writes rely on the version until it commits.
        return await _SaveGroupAsync(
                connection,
                transaction,
                names,
                providerName,
                providerKey,
                expectedVersion,
                inserted,
                updated,
                deleted,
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
        HashSet<string> names,
        string providerName,
        string? providerKey,
        string expectedVersion,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        bool holdScope,
        CancellationToken cancellationToken
    )
    {
        var (sql, bind) = _ByNames(names, providerName, providerKey);

        if (holdScope)
        {
            // Before the read, so at read committed the read sees what the transaction it waited for committed.
            await _HoldAsync(connection, transaction, [_Scope(providerName, providerKey)], cancellationToken)
                .ConfigureAwait(false);
        }

        var current = await _ReadAsync(connection, transaction, sql, bind, cancellationToken).ConfigureAwait(false);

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

        await _WriteAsync(connection, transaction, inserted, updated, deleted, cancellationToken).ConfigureAwait(false);

        return SettingValueVersion.Compute(
            providerName,
            providerKey,
            names,
            await _ReadAsync(connection, transaction, sql, bind, cancellationToken).ConfigureAwait(false)
        );
    }

    private async Task _SaveAsync(
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken
    )
    {
        _ValidateInsertedScopes(inserted);

        if (inserted.Count == 0 && updated.Count == 0 && deleted.Count == 0)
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
        await _HoldAsync(connection, transaction, _Scopes(inserted, updated, deleted), cancellationToken)
            .ConfigureAwait(false);
        await _WriteAsync(connection, transaction, inserted, updated, deleted, cancellationToken).ConfigureAwait(false);

        // Disposing an uncommitted transaction rolls it back, so a statement that throws above undoes every earlier
        // one in the batch.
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
                [
                    (_providerName, _lengths.SettingValuesProviderNameMaxLength),
                    (_providerKey, _lengths.SettingValuesProviderKeyMaxLength),
                ],
                tables.Column("Revision"),
                scopes,
                options.CommandTimeoutSeconds,
                cancellationToken
            ),
            cancellationToken
        );
    }

    private IEnumerable<string?[]> _Scopes(
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted
    )
    {
        return inserted.Concat(updated).Concat(deleted).Select(x => _Scope(x.ProviderName, x.ProviderKey));
    }

    private string?[] _Scope(string providerName, string? providerKey)
    {
        _EnsureScopeFits(providerName, providerKey);

        return [providerName, providerKey];
    }

    /// <summary>
    /// Refuses the records before a caller's unit is marked as one that cannot be replayed, which building their scopes
    /// is too late for.
    /// </summary>
    private void _EnsureScopesFit(IReadOnlyCollection<SettingValueRecord> records)
    {
        foreach (var record in records)
        {
            _EnsureScopeFits(record.ProviderName, record.ProviderKey);
        }
    }

    /// <summary>
    /// Refuses a value its column cannot hold, before the first statement of the write, so a caller's transaction stays
    /// usable and the message names the option to raise.
    /// </summary>
    private void _EnsureScopeFits(string providerName, string? providerKey)
    {
        var names = SettingsStorageOptionsRules.ScopeLengthOptions;
        RelationalColumnLength.EnsureFits(providerName, _lengths.SettingValuesProviderNameMaxLength, names[0]);
        RelationalColumnLength.EnsureFits(providerKey ?? "", _lengths.SettingValuesProviderKeyMaxLength, names[1]);
    }

    private async Task _WriteAsync(
        DbConnection connection,
        DbTransaction transaction,
        IReadOnlyCollection<SettingValueRecord> inserted,
        IReadOnlyCollection<SettingValueRecord> updated,
        IReadOnlyCollection<SettingValueRecord> deleted,
        CancellationToken cancellationToken
    )
    {
        if (inserted.Count != 0)
        {
            await _InsertAsync(connection, transaction, inserted, cancellationToken).ConfigureAwait(false);
        }

        if (updated.Count != 0)
        {
            await _UpdateAsync(connection, transaction, updated, cancellationToken).ConfigureAwait(false);
        }

        if (deleted.Count != 0)
        {
            await using var command = _CreateCommand(connection, transaction, _delete);
            _dialect.AddListParameter(command, "Ids", SqlColumnType.Guid, deleted.Select(x => x.Id).ToList());
            await RelationalSqlCancellation
                .ObserveAsync(command.ExecuteNonQueryAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task _InsertAsync(
        DbConnection connection,
        DbTransaction transaction,
        IReadOnlyCollection<SettingValueRecord> inserted,
        CancellationToken cancellationToken
    )
    {
        foreach (var chunk in inserted.Chunk(_MaxRowsPerInsert))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var command = _CreateCommand(
                connection,
                transaction,
                _insertSql.GetOrAdd(chunk.Length, _BuildInsertSql)
            );

            for (var rowIndex = 0; rowIndex < chunk.Length; rowIndex++)
            {
                _AddInsertParameters(command, chunk[rowIndex], rowIndex);
            }

            await RelationalSqlCancellation
                .ObserveAsync(command.ExecuteNonQueryAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task _UpdateAsync(
        DbConnection connection,
        DbTransaction transaction,
        IReadOnlyCollection<SettingValueRecord> updated,
        CancellationToken cancellationToken
    )
    {
        if (updated.Count == 1 || !connection.CanCreateBatch)
        {
            foreach (var setting in updated)
            {
                await using var command = _CreateCommand(connection, transaction, _update);
                _AddUpdateParameters(command, setting);
                var affected = await RelationalSqlCancellation
                    .ObserveAsync(command.ExecuteNonQueryAsync(cancellationToken), cancellationToken)
                    .ConfigureAwait(false);

                // An update that matched no row means another writer deleted it after the caller read it. Failing rolls
                // the batch back so the caller can re-read and retry, instead of silently dropping that value.
                if (affected == 0)
                {
                    throw new DBConcurrencyException("A value record in the batch was deleted by another writer.");
                }
            }

            return;
        }

        foreach (var chunk in updated.Chunk(_MaxRowsPerUpdate))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var batch = connection.CreateBatch();
            batch.Transaction = transaction;
            batch.Timeout = options.CommandTimeoutSeconds;

            // The dialect binds parameters onto a DbCommand, so each statement is bound on a scratch command and its
            // parameters are moved to the batch command.
            await using (var binder = connection.CreateCommand())
            {
                foreach (var setting in chunk)
                {
                    binder.Parameters.Clear();
                    _AddUpdateParameters(binder, setting);

                    var statement = batch.CreateBatchCommand();
                    statement.CommandType = CommandType.Text;
                    statement.CommandText = _update;
                    var bound = new DbParameter[binder.Parameters.Count];
                    binder.Parameters.CopyTo(bound, 0);
                    binder.Parameters.Clear();
                    statement.Parameters.AddRange(bound);
                    batch.BatchCommands.Add(statement);
                }

                binder.Parameters.Clear();
            }

            var affected = await RelationalSqlCancellation
                .ObserveAsync(batch.ExecuteNonQueryAsync(cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            // Each UPDATE targets a primary key (0 or 1 row), so fewer affected rows than statements means another
            // writer deleted at least one row after the caller read it.
            if (affected != chunk.Length)
            {
                throw new DBConcurrencyException("A value record in the batch was deleted by another writer.");
            }
        }
    }

    private void _AddInsertParameters(DbCommand command, SettingValueRecord setting, int rowIndex)
    {
        _dialect.AddParameter(command, _ParameterName("Id", rowIndex), SqlColumnType.Guid, setting.Id);
        _dialect.AddParameter(command, _ParameterName("Name", rowIndex), _Written, setting.Name);
        _dialect.AddParameter(command, _ParameterName("Value", rowIndex), _Written, setting.Value);
        _dialect.AddParameter(command, _ParameterName("ProviderName", rowIndex), _Written, setting.ProviderName);
        _dialect.AddParameter(command, _ParameterName("ProviderKey", rowIndex), _Written, setting.ProviderKey);
        // A caller-supplied CreatedAt is kept, as the EF path does, so pinned and backfilled timestamps round-trip;
        // only a default one is stamped now.
        _dialect.AddParameter(
            command,
            _ParameterName("CreatedAt", rowIndex),
            SqlColumnType.Timestamp,
            setting.CreatedAt == default ? timeProvider.GetUtcNow() : setting.CreatedAt
        );
    }

    private void _AddUpdateParameters(DbCommand command, SettingValueRecord setting)
    {
        _dialect.AddParameter(command, "Id", SqlColumnType.Guid, setting.Id);
        _dialect.AddParameter(command, "Value", _Written, setting.Value);
        _dialect.AddParameter(
            command,
            "UpdatedAt",
            SqlColumnType.Timestamp,
            setting.UpdatedAt is { } updatedAt && updatedAt != default ? updatedAt : timeProvider.GetUtcNow()
        );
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

    private (string Sql, Action<DbCommand> Bind) _ByNames(
        HashSet<string> names,
        string providerName,
        string? providerKey
    )
    {
        var nameList = SqlColumnType.LookupText(_lengths.SettingValuesNameMaxLength, names);

        return ($"{_select} WHERE {_dialect.InList(_name, "Names", nameList)} AND {_byScope};", command =>
        {
            _dialect.AddListParameter(command, "Names", nameList, names);
            _AddScope(command, providerName, providerKey);
        });
    }

    private (string Sql, Action<DbCommand> Bind) _ByProviderKeys(
        string providerName,
        IReadOnlyCollection<string> providerKeys
    )
    {
        var keyList = SqlColumnType.LookupText(_lengths.SettingValuesProviderKeyMaxLength, providerKeys);
        var sql =
            $"{_select} WHERE {_providerName} = @ProviderName"
            + $" AND {_dialect.InList(_providerKey, "ProviderKeys", keyList)};";

        return (sql, command =>
        {
            _AddFilter(command, "ProviderName", _lengths.SettingValuesProviderNameMaxLength, providerName);
            _dialect.AddListParameter(command, "ProviderKeys", keyList, providerKeys);
        });
    }

    private (string Sql, Action<DbCommand> Bind) _ByProviderKeyPrefix(string providerName, string providerKeyPrefix)
    {
        var sql =
            $"{_select} WHERE {_providerName} = @ProviderName"
            + $" AND {_dialect.StartsWithOrdinal(_providerKey, "ProviderKeyPrefix")};";

        return (sql, command =>
        {
            _AddFilter(command, "ProviderName", _lengths.SettingValuesProviderNameMaxLength, providerName);
            _AddFilter(command, "ProviderKeyPrefix", _lengths.SettingValuesProviderKeyMaxLength, providerKeyPrefix);
        });
    }

    private static void _ValidateScope(string? providerName, string? providerKey) =>
        SettingValueScopeValidation.ValidateScope(providerName, providerKey);

    private static void _ValidateInsertedScopes(IReadOnlyCollection<SettingValueRecord> inserted) =>
        SettingValueScopeValidation.ValidateInsertedScopes(inserted);

    private void _AddScope(DbCommand command, string providerName, string? providerKey)
    {
        _AddFilter(command, "ProviderName", _lengths.SettingValuesProviderNameMaxLength, providerName);
        _AddFilter(command, "ProviderKey", _lengths.SettingValuesProviderKeyMaxLength, providerKey);
    }

    private async Task<List<SettingValueRecord>> _ReadAsync(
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

    private async Task<List<SettingValueRecord>> _ReadAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        Action<DbCommand> bind,
        CancellationToken cancellationToken
    )
    {
        var result = new List<SettingValueRecord>();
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
                SettingValueRecord.FromStorage(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    await RelationalSqlCancellation
                        .ObserveAsync(reader.IsDBNullAsync(4, cancellationToken), cancellationToken)
                        .ConfigureAwait(false)
                        ? null
                        : reader.GetString(4),
                    await RelationalSqlCancellation
                        .ObserveAsync(
                            reader.GetFieldValueAsync<DateTimeOffset>(5, cancellationToken),
                            cancellationToken
                        )
                        .ConfigureAwait(false),
                    await RelationalSqlCancellation
                        .ObserveAsync(reader.IsDBNullAsync(6, cancellationToken), cancellationToken)
                        .ConfigureAwait(false)
                        ? null
                        : await RelationalSqlCancellation
                            .ObserveAsync(
                                reader.GetFieldValueAsync<DateTimeOffset>(6, cancellationToken),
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

    private static string _BuildSelect(RelationalSettingsTables t)
    {
        return $"SELECT {t.Column("Id")}, {t.Column("Name")}, {t.Column("Value")}, {t.Column("ProviderName")}, "
            + $"{t.Column("ProviderKey")}, {t.Column("CreatedAt")}, {t.Column("UpdatedAt")} FROM {t.Values}";
    }

    // Null-safe on both engines: a null key matches only the host-scope rows.
    private static string _BuildByScope(RelationalSettingsTables t)
    {
        var providerKey = t.Column("ProviderKey");

        return $"{t.Column("ProviderName")} = @ProviderName "
            + $"AND (({providerKey} IS NULL AND @ProviderKey IS NULL) OR {providerKey} = @ProviderKey)";
    }

    private string _BuildInsertSql(int rowCount)
    {
        var builder = new StringBuilder(160 + (rowCount * 120))
            .Append("INSERT INTO ")
            .Append(tables.Values)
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

    private static string _ParameterName(string name, int rowIndex)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{name}_{rowIndex}");
    }

    private static string _BuildUpdate(RelationalSettingsTables t)
    {
        return $"UPDATE {t.Values} SET {t.Column("Value")} = @Value, {t.Column("UpdatedAt")} = @UpdatedAt "
            + $"WHERE {t.Column("Id")} = @Id;";
    }
}
#pragma warning restore CA2100
