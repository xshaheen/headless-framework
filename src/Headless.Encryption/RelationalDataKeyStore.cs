// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Sql;

namespace Headless.Encryption;

/// <summary>
/// The one relational data-key store, written once against <see cref="ISqlDialect" />: plain reads, an
/// insert-if-absent keyed by (scope, kind, version) so racing creators agree on one key, a keyed update for re-wrap,
/// and a shred that deletes a scope's keys and marks the scope. Every call is autonomous: its own connection and short
/// transaction.
/// </summary>
/// <remarks>
/// An insert and a shred of one scope serialize on the scope's row in the scopes table: each first creates the row if
/// absent, then takes its update lock, and only then reads or changes the scope's keys. An insert that queues behind a
/// shred sees the shredded marker and is refused; one that went first commits a key the shred then deletes. Both take
/// the scope row before any key row, so the two never deadlock on each other.
/// </remarks>
#pragma warning disable CA2100 // SQL text comes from the dialect over validated schema and table names; values are parameters.
internal sealed class RelationalDataKeyStore : IDataKeyStore
{
    private readonly ISqlDialect _dialect;
    private readonly RelationalEncryptionKeyStoreOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly string _getSql;
    private readonly string _getActiveSql;
    private readonly string _getVersionSql;
    private readonly string _listScopeSql;
    private readonly string _listFirstSql;
    private readonly string _listAfterSql;
    private readonly string _insertSql;
    private readonly string _replaceSql;
    private readonly string _deleteScopeSql;
    private readonly string _deleteSupersededSql;
    private readonly string _getSupersedingCreatedAtSql;
    private readonly string _getUtcNowSql;
    private readonly string _scopeEnsureSql;
    private readonly string _scopeLockSql;
    private readonly string _scopeReopenSql;
    private readonly string _scopeShredSql;
    private readonly string _isScopeShreddedSql;
    private readonly string _listShreddedScopesSql;

    public RelationalDataKeyStore(
        ISqlDialect dialect,
        RelationalEncryptionKeyStoreOptions options,
        TimeProvider timeProvider
    )
    {
        _dialect = Argument.IsNotNull(dialect);
        _options = Argument.IsNotNull(options);
        _timeProvider = Argument.IsNotNull(timeProvider);

        var table = dialect.Qualify(options.Schema, options.TableName);
        var scopes = dialect.Qualify(options.Schema, options.ScopesTableName);
        var c = new DataKeyColumns(dialect);
        var select =
            $"SELECT {c.KeyId}, {c.Scope}, {c.Kind}, {c.Version}, {c.KekProvider}, {c.KekId}, {c.WrappedKey}, {c.CreatedAt} FROM {table}";

        _getSql = $"{select} WHERE {c.KeyId} = @KeyId;";
        _getActiveSql =
            $"{select} WHERE {c.Scope} = @Scope AND {c.Kind} = @Kind ORDER BY {c.Version} DESC {dialect.Limit("Limit")};";
        _getVersionSql = $"{select} WHERE {c.Scope} = @Scope AND {c.Kind} = @Kind AND {c.Version} = @Version;";
        _listScopeSql = $"{select} WHERE {c.Scope} = @Scope;";
        _listFirstSql = $"{select} ORDER BY {c.KeyId} {dialect.Limit("Limit")};";
        _listAfterSql = $"{select} WHERE {c.KeyId} > @After ORDER BY {c.KeyId} {dialect.Limit("Limit")};";
        _insertSql = dialect.Render(
            new SqlInsertIfAbsent(
                table,
                [new(c.Scope, "Scope"), new(c.Kind, "Kind"), new(c.Version, "Version")],
                [c.KeyId, c.KekProvider, c.KekId, c.WrappedKey, c.CreatedAt],
                ["@KeyId", "@KekProvider", "@KekId", "@WrappedKey", SqlDialectTokens.Now],
                [c.KeyId]
            )
        );
        _replaceSql =
            $"UPDATE {table} SET {c.KekProvider} = @KekProvider, {c.KekId} = @KekId, {c.WrappedKey} = @WrappedKey WHERE {c.KeyId} = @KeyId;";
        _deleteScopeSql = $"DELETE FROM {table} WHERE {c.Scope} = @Scope;";
        _deleteSupersededSql = dialect.Render(
            new SqlClockedStatement(
                $"DELETE FROM {table} WHERE {c.Scope} = @Scope AND {c.Kind} = @Kind AND {c.Version} = @Version "
                    + $"AND EXISTS (SELECT 1 FROM {table} newer WHERE newer.{c.Scope} = @Scope AND newer.{c.Kind} = @Kind "
                    + $"AND newer.{c.Version} = (SELECT MIN(s.{c.Version}) FROM {table} s WHERE s.{c.Scope} = @Scope "
                    + $"AND s.{c.Kind} = @Kind AND s.{c.Version} > @Version) "
                    + $"AND {dialect.ShiftByDuration("newer." + c.CreatedAt, "MinimumSupersededAge")} <= {SqlDialectTokens.Now});"
            )
            {
                ReadsOneRow = true,
            }
        );
        _getSupersedingCreatedAtSql =
            $"SELECT newer.{c.CreatedAt} FROM {table} target "
            + $"INNER JOIN {table} newer ON newer.{c.Scope} = target.{c.Scope} AND newer.{c.Kind} = target.{c.Kind} "
            + $"AND newer.{c.Version} > target.{c.Version} "
            + $"WHERE target.{c.Scope} = @Scope AND target.{c.Kind} = @Kind AND target.{c.Version} = @Version "
            + $"ORDER BY newer.{c.Version} ASC {dialect.Limit("Limit")};";
        _getUtcNowSql = dialect.Render(
            new SqlClockedStatement($"SELECT {SqlDialectTokens.Now};") { ReadsOneRow = true }
        );
        _scopeEnsureSql = dialect.Render(
            new SqlInsertIfAbsent(scopes, [new(c.Scope, "Scope")], [c.CreatedAt], [SqlDialectTokens.Now], [c.Scope])
        );
        _scopeLockSql = dialect.Render(new SqlLockedRead(scopes, [new(c.Scope, "Scope")], [c.ShreddedAt]));
        _scopeReopenSql = $"UPDATE {scopes} SET {c.ShreddedAt} = NULL WHERE {c.Scope} = @Scope;";
        _scopeShredSql = dialect.Render(
            new SqlClockedStatement(
                $"UPDATE {scopes} SET {c.ShreddedAt} = {SqlDialectTokens.Now} WHERE {c.Scope} = @Scope;"
            )
        );
        _isScopeShreddedSql = $"SELECT 1 FROM {scopes} WHERE {c.Scope} = @Scope AND {c.ShreddedAt} IS NOT NULL;";
        _listShreddedScopesSql = $"SELECT {c.Scope} FROM {scopes} WHERE {c.ShreddedAt} IS NOT NULL ORDER BY {c.Scope};";
    }

    public Task<StoredDataKey?> GetAsync(Guid keyId, CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "encryption.get",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _getSql);
                _dialect.AddParameter(command, "KeyId", SqlColumnType.Guid, keyId);

                return await _ReadSingleAsync(command, ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<StoredDataKey?> GetActiveAsync(string scope, DataKeyKind kind, CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "encryption.get_active",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _getActiveSql);
                _AddScope(command, scope);
                _dialect.AddParameter(command, "Kind", SqlColumnType.Int16, (short)kind);
                _dialect.AddParameter(command, "Limit", SqlColumnType.Int32, 1);

                return await _ReadSingleAsync(command, ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<StoredDataKey?> GetVersionAsync(
        string scope,
        DataKeyKind kind,
        int version,
        CancellationToken cancellationToken
    )
    {
        return _RunReadAsync(
            "encryption.get_version",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _getVersionSql);
                _AddScope(command, scope);
                _dialect.AddParameter(command, "Kind", SqlColumnType.Int16, (short)kind);
                _dialect.AddParameter(command, "Version", SqlColumnType.Int32, version);

                return await _ReadSingleAsync(command, ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<StoredDataKey>> ListScopeAsync(string scope, CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "encryption.list_scope",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _listScopeSql);
                _AddScope(command, scope);

                return await _ReadAllAsync(command, ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<StoredDataKey>> ListAsync(
        Guid? afterKeyId,
        int limit,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositive(limit);

        return _RunReadAsync(
            "encryption.list",
            async (connection, ct) =>
            {
                await using var command = _Command(
                    connection,
                    transaction: null,
                    afterKeyId is null ? _listFirstSql : _listAfterSql
                );

                if (afterKeyId is { } after)
                {
                    _dialect.AddParameter(command, "After", SqlColumnType.Guid, after);
                }

                _dialect.AddParameter(command, "Limit", SqlColumnType.Int32, limit);

                return await _ReadAllAsync(command, ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<DataKeyInsertResult> TryInsertAsync(
        StoredDataKey key,
        bool reopenShreddedScope,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(key);
        Argument.IsPositive(key.Version);
        Argument.HasMaxLength(key.KekProvider, DataKeyFieldLimits.KekProviderMaxLength);
        Argument.HasMaxLength(key.WrappedKey.KekId, DataKeyFieldLimits.KekIdMaxLength);

        return _RunAsync(
            "encryption.insert",
            async (connection, transaction, ct) =>
            {
                if (await _LockScopeAsync(connection, transaction, key.Scope, ct).ConfigureAwait(false))
                {
                    if (!reopenShreddedScope)
                    {
                        return DataKeyInsertResult.ScopeShredded;
                    }

                    await using var reopen = _Command(connection, transaction, _scopeReopenSql);
                    _AddScope(reopen, key.Scope);
                    await reopen.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using var command = _Command(connection, transaction, _insertSql);
                _AddScope(command, key.Scope);
                _dialect.AddParameter(command, "Kind", SqlColumnType.Int16, (short)key.Kind);
                _dialect.AddParameter(command, "Version", SqlColumnType.Int32, key.Version);
                _dialect.AddParameter(command, "KeyId", SqlColumnType.Guid, key.KeyId);
                _AddWrapped(command, key.KekProvider, key.WrappedKey);

                var inserted = await SqlFencedCommand
                    .ExecuteAsync(
                        command,
                        lockedRead: false,
                        static (_, _) => ValueTask.FromResult(new object()),
                        static (_, _) => ValueTask.FromResult(true),
                        ct
                    )
                    .ConfigureAwait(false);

                return inserted.IsAccepted ? DataKeyInsertResult.Inserted : DataKeyInsertResult.VersionTaken;
            },
            cancellationToken
        );
    }

    public Task<bool> ReplaceWrappedKeyAsync(
        Guid keyId,
        string kekProvider,
        WrappedDataKey wrappedKey,
        CancellationToken cancellationToken
    )
    {
        Argument.HasMaxLength(kekProvider, DataKeyFieldLimits.KekProviderMaxLength);
        Argument.IsNotNull(wrappedKey);
        Argument.HasMaxLength(wrappedKey.KekId, DataKeyFieldLimits.KekIdMaxLength);

        return _RunAsync(
            "encryption.rewrap",
            async (connection, transaction, ct) =>
            {
                await using var command = _Command(connection, transaction, _replaceSql);
                _dialect.AddParameter(command, "KeyId", SqlColumnType.Guid, keyId);
                _AddWrapped(command, kekProvider, wrappedKey);

                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
            },
            cancellationToken
        );
    }

    public Task<int> ShredScopeAsync(string scope, CancellationToken cancellationToken)
    {
        return _RunAsync(
            "encryption.shred",
            async (connection, transaction, ct) =>
            {
                await _LockScopeAsync(connection, transaction, scope, ct).ConfigureAwait(false);

                await using (var mark = _Command(connection, transaction, _scopeShredSql))
                {
                    _AddScope(mark, scope);
                    await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using var command = _Command(connection, transaction, _deleteScopeSql);
                _AddScope(command, scope);

                return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<bool> IsScopeShreddedAsync(string scope, CancellationToken cancellationToken)
    {
        DataKeyScope.Validate(scope, nameof(scope));

        return _RunReadAsync(
            "encryption.is_scope_shredded",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _isScopeShreddedSql);
                _AddScope(command, scope);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);

                return await reader.ReadAsync(ct).ConfigureAwait(false);
            },
            cancellationToken
        );
    }

    public Task<IReadOnlyList<string>> ListShreddedScopesAsync(CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "encryption.list_shredded_scopes",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _listShreddedScopesSql);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                var scopes = new List<string>();

                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    scopes.Add(reader.GetString(0));
                }

                return (IReadOnlyList<string>)scopes;
            },
            cancellationToken
        );
    }

    public Task<DateTimeOffset> GetUtcNowAsync(CancellationToken cancellationToken)
    {
        return _RunReadAsync(
            "encryption.now",
            async (connection, ct) =>
            {
                await using var command = _Command(connection, transaction: null, _getUtcNowSql);
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await reader.ReadAsync(ct).ConfigureAwait(false);

                return (await reader.GetFieldValueAsync<DateTimeOffset>(0, ct).ConfigureAwait(false)).ToUniversalTime();
            },
            cancellationToken
        );
    }

    public Task<DataKeyDeleteSupersededResult> DeleteSupersededVersionAsync(
        string scope,
        DataKeyKind kind,
        int version,
        TimeSpan minimumSupersededAge,
        CancellationToken cancellationToken
    )
    {
        Argument.IsPositiveOrZero(minimumSupersededAge);

        return _RunAsync(
            "encryption.retire",
            async (connection, transaction, ct) =>
            {
                await using (var command = _Command(connection, transaction, _deleteSupersededSql))
                {
                    _AddScope(command, scope);
                    _dialect.AddParameter(command, "Kind", SqlColumnType.Int16, (short)kind);
                    _dialect.AddParameter(command, "Version", SqlColumnType.Int32, version);
                    _dialect.AddDuration(command, "MinimumSupersededAge", minimumSupersededAge);

                    if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0)
                    {
                        return DataKeyDeleteSupersededResult.Deleted();
                    }
                }

                // Distinguish a version whose superseding key is still inside the wait window from an absent or active
                // version, using the same transaction so the caller gets the store-clock retry instant.
                await using var check = _Command(connection, transaction, _getSupersedingCreatedAtSql);
                _AddScope(check, scope);
                _dialect.AddParameter(check, "Kind", SqlColumnType.Int16, (short)kind);
                _dialect.AddParameter(check, "Version", SqlColumnType.Int32, version);
                _dialect.AddParameter(check, "Limit", SqlColumnType.Int32, 1);

                await using var reader = await check.ExecuteReaderAsync(ct).ConfigureAwait(false);

                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var supersedingCreatedAt = await reader
                        .GetFieldValueAsync<DateTimeOffset>(0, ct)
                        .ConfigureAwait(false);

                    return DataKeyDeleteSupersededResult.TooEarly(
                        supersedingCreatedAt.ToUniversalTime() + minimumSupersededAge
                    );
                }

                return DataKeyDeleteSupersededResult.NotSuperseded();
            },
            cancellationToken
        );
    }

    /// <summary>
    /// Creates the scope's row if absent and takes its update lock until the transaction ends.
    /// </summary>
    /// <returns><see langword="true" /> when the scope is marked shredded.</returns>
    private async Task<bool> _LockScopeAsync(
        DbConnection connection,
        DbTransaction transaction,
        string scope,
        CancellationToken cancellationToken
    )
    {
        await using (var ensure = _Command(connection, transaction, _scopeEnsureSql))
        {
            _AddScope(ensure, scope);
            await ensure.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using var command = _Command(connection, transaction, _scopeLockSql);
        _AddScope(command, scope);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            && !await reader.IsDBNullAsync(0, cancellationToken).ConfigureAwait(false);
    }

    // Every read is one statement, so it runs with no transaction: it reads one consistent view either way, and on
    // SQLite it then takes no write lock.
    private async Task<T> _RunReadAsync<T>(
        string operation,
        Func<DbConnection, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return await SqlAutonomousRead
            .RunAsync(
                operation,
                () => _dialect.CreateConnection(_options.ConnectionString),
                body,
                _timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task<T> _RunAsync<T>(
        string operation,
        Func<DbConnection, DbTransaction, CancellationToken, Task<T>> body,
        CancellationToken cancellationToken
    )
    {
        return await SqlAutonomousTransaction
            .RunAsync(
                operation,
                () => _dialect.CreateConnection(_options.ConnectionString),
                body,
                _timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private DbCommand _Command(DbConnection connection, DbTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = _options.CommandTimeoutSeconds;

        return command;
    }

    private void _AddScope(DbCommand command, string scope)
    {
        _dialect.AddParameter(
            command,
            "Scope",
            SqlColumnType.KeyText(DataKeyFieldLimits.ScopeMaxLength),
            Argument.IsNotNull(scope)
        );
    }

    private void _AddWrapped(DbCommand command, string kekProvider, WrappedDataKey wrappedKey)
    {
        _dialect.AddParameter(
            command,
            "KekProvider",
            SqlColumnType.Text(DataKeyFieldLimits.KekProviderMaxLength),
            kekProvider
        );
        _dialect.AddParameter(
            command,
            "KekId",
            SqlColumnType.Text(DataKeyFieldLimits.KekIdMaxLength),
            wrappedKey.KekId
        );
        _dialect.AddParameter(command, "WrappedKey", SqlColumnType.Binary, wrappedKey.Ciphertext);
    }

    private static async Task<StoredDataKey?> _ReadSingleAsync(DbCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? await _ReadAsync(reader, cancellationToken).ConfigureAwait(false)
            : null;
    }

    private static async Task<IReadOnlyList<StoredDataKey>> _ReadAllAsync(
        DbCommand command,
        CancellationToken cancellationToken
    )
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var keys = new List<StoredDataKey>();

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            keys.Add(await _ReadAsync(reader, cancellationToken).ConfigureAwait(false));
        }

        return keys;
    }

    private static async Task<StoredDataKey> _ReadAsync(DbDataReader reader, CancellationToken cancellationToken)
    {
        return new StoredDataKey
        {
            KeyId = reader.GetGuid(0),
            Scope = reader.GetString(1),
            Kind = (DataKeyKind)reader.GetInt16(2),
            Version = reader.GetInt32(3),
            KekProvider = reader.GetString(4),
            WrappedKey = new WrappedDataKey
            {
                KekId = reader.GetString(5),
                Ciphertext = await reader.GetFieldValueAsync<byte[]>(6, cancellationToken).ConfigureAwait(false),
            },
            CreatedAt = await reader.GetFieldValueAsync<DateTimeOffset>(7, cancellationToken).ConfigureAwait(false),
        };
    }
}
#pragma warning restore CA2100

/// <summary>The key and scope tables' columns, in each dialect's naming convention and quoted.</summary>
internal sealed class DataKeyColumns(ISqlDialect dialect)
{
    public string KeyId { get; } = _Column(dialect, "KeyId");

    public string Scope { get; } = _Column(dialect, "Scope");

    public string Kind { get; } = _Column(dialect, "Kind");

    public string Version { get; } = _Column(dialect, "Version");

    public string KekProvider { get; } = _Column(dialect, "KekProvider");

    public string KekId { get; } = _Column(dialect, "KekId");

    public string WrappedKey { get; } = _Column(dialect, "WrappedKey");

    public string CreatedAt { get; } = _Column(dialect, "CreatedAt");

    public string ShreddedAt { get; } = _Column(dialect, "ShreddedAt");

    private static string _Column(ISqlDialect dialect, string pascalName) => dialect.Quote(dialect.Name(pascalName));
}
