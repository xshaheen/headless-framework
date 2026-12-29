// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;
using IColumnMapping = Microsoft.EntityFrameworkCore.Metadata.IColumnMapping;

namespace Headless.EntityFramework.Internal;

/// <summary>
/// Keeps every other transaction from writing to a scope until the context's current transaction ends, by incrementing
/// the revision of the scope's row.
/// </summary>
/// <remarks>
/// <para>
/// The hold is a write, not a named lock or a locking read, so it also protects a transaction whose snapshot is older
/// than the last hold of the scope: the engine fails that write, or finds no row to update, instead of letting the
/// transaction go on with the old rows its snapshot shows. Never delete a scope row, because a transaction with an old
/// snapshot could then insert it again.
/// </para>
/// <para>
/// The statements are built from the model and never go through
/// <see cref="DbContext.SaveChangesAsync(CancellationToken)" />, so interceptors and a save pipeline never audit or
/// announce the row.
/// </para>
/// </remarks>
internal static class EfScopeHold
{
    /// <summary>The property every scope entity counts its holds in.</summary>
    public const string RevisionProperty = "Revision";

    private const string _Savepoint = "HeadlessScopeHold";

    /// <summary>
    /// Holds every scope in <paramref name="scopes" />, in one ordinal order whatever order the caller passes, so two
    /// transactions that hold the same scopes wait for each other instead of deadlocking.
    /// </summary>
    /// <typeparam name="TScope">The mapped scope entity, whose primary key holds only text columns.</typeparam>
    /// <param name="context">The context, with a transaction open.</param>
    /// <param name="scopes">The key values of each scope, in primary-key order; null means empty.</param>
    /// <param name="lengthOptions">The option that sets the length of each key column, in primary-key order.</param>
    /// <param name="beforeFirstStatement">
    /// What the caller does once every key fits its column, so a refused key leaves the caller's unit as it was.
    /// </param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <exception cref="ArgumentException">A key value does not fit its column. No statement ran.</exception>
    /// <exception cref="DBConcurrencyException">
    /// Another transaction created the scope's row after the current transaction's snapshot.
    /// </exception>
    public static async Task TakeAsync<TScope>(
        DbContext context,
        IEnumerable<string?[]> scopes,
        IReadOnlyList<string> lengthOptions,
        Action? beforeFirstStatement,
        CancellationToken cancellationToken
    )
        where TScope : class
    {
        var ordered = new SortedSet<string[]>(
            scopes.Select(static scope => Array.ConvertAll(scope, static value => value ?? "")),
            Comparer<string[]>.Create(_CompareOrdinal)
        );

        if (ordered.Count == 0)
        {
            return;
        }

        var statements = new Statements(context, typeof(TScope));

        // Before the first statement, so a caller's transaction stays usable.
        foreach (var scope in ordered)
        {
            statements.EnsureFits(scope, lengthOptions);
        }

        beforeFirstStatement?.Invoke();

        foreach (var scope in ordered)
        {
            var held = context.Database.ProviderName switch
            {
                "Npgsql.EntityFrameworkCore.PostgreSQL" => await statements
                    .ExecuteAsync(statements.PostgreSqlUpsert, scope, cancellationToken)
                    .ConfigureAwait(false),
                "Microsoft.EntityFrameworkCore.SqlServer" => await statements
                    .ExecuteSqlServerUpsertAsync(scope, cancellationToken)
                    .ConfigureAwait(false),
                _ => await _UpdateOrInsertAsync(statements, scope, cancellationToken).ConfigureAwait(false),
            };

            if (!held)
            {
                throw new DBConcurrencyException("The scope was written after the transaction's snapshot began.");
            }
        }
    }

    /// <summary>
    /// Keeps the scope table's key within SQL Server's index limits: a clustered key stops at 900 bytes, and the values
    /// table's indexes, which hold the same columns, allow 1,700. Other providers ignore the annotation.
    /// </summary>
    public static void IsNonclusteredOnSqlServer(this KeyBuilder key)
    {
        key.HasAnnotation("SqlServer:Clustered", value: false);
    }

    private static async Task<bool> _UpdateOrInsertAsync(
        Statements statements,
        string[] scope,
        CancellationToken cancellationToken
    )
    {
        if (await statements.ExecuteAsync(statements.Update, scope, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // A duplicate key may end the transaction on some engines, so the insert can be undone alone.
        var transaction = statements.Context.Database.CurrentTransaction!;
        await transaction.CreateSavepointAsync(_Savepoint, cancellationToken).ConfigureAwait(false);

        try
        {
            await statements.ExecuteAsync(statements.Insert, scope, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (RelationalFaults.IsUniqueViolation(exception))
        {
            await transaction.RollbackToSavepointAsync(_Savepoint, cancellationToken).ConfigureAwait(false);

            // Another transaction created the row in between. A row that stays invisible is newer than the snapshot.
            return await statements.ExecuteAsync(statements.Update, scope, cancellationToken).ConfigureAwait(false);
        }

        await transaction.ReleaseSavepointAsync(_Savepoint, cancellationToken).ConfigureAwait(false);

        return true;
    }

    private static int _CompareOrdinal(string[] left, string[] right)
    {
        for (var i = 0; i < left.Length; i++)
        {
            if (string.CompareOrdinal(left[i], right[i]) is var order and not 0)
            {
                return order;
            }
        }

        return 0;
    }

    /// <summary>The hold's statements, with the table and column names the model maps.</summary>
    private sealed class Statements
    {
        private readonly Type _scopeType;
        private readonly IColumnMapping[] _key;
        private readonly string[] _parameters;
        private readonly string _heldParameter;
        private readonly string _table;
        private readonly string _keyColumns;
        private readonly string _keySignature;
        private readonly string _revision;

        public Statements(DbContext context, Type scopeType)
        {
            Context = context;
            _scopeType = scopeType;
            var helper = context.GetService<ISqlGenerationHelper>();
            var entity = context.Model.FindEntityType(scopeType)!;
            var mapping = entity.GetTableMappings().Single();
            _key =
            [
                .. entity
                    .FindPrimaryKey()!
                    .Properties.Select(property => mapping.ColumnMappings.Single(x => x.Property == property)),
            ];
            _parameters =
            [
                .. _key.Select(
                    (_, i) => helper.GenerateParameterName($"scope{i.ToString(CultureInfo.InvariantCulture)}")
                ),
            ];
            _heldParameter = helper.GenerateParameterName("held");
            _table = helper.DelimitIdentifier(mapping.Table.Name, mapping.Table.Schema);
            _keyColumns = string.Join(", ", _key.Select(x => helper.DelimitIdentifier(x.Column.Name)));
            _keySignature = string.Join(',', _key.Select(x => helper.DelimitIdentifier(x.Column.Name)));
            _revision = helper.DelimitIdentifier(
                mapping.ColumnMappings.Single(x => x.Property.Name is RevisionProperty).Column.Name
            );
            Filter = string.Join(
                " AND ",
                _key.Select((x, i) => $"{helper.DelimitIdentifier(x.Column.Name)} = {_parameters[i]}")
            );
        }

        public DbContext Context { get; }

        private string Filter { get; }

        public string Update => $"UPDATE {_table} SET {_revision} = {_revision} + 1 WHERE {Filter}";

        public string Insert =>
            $"INSERT INTO {_table} ({_keyColumns}, {_revision}) VALUES ({string.Join(", ", _parameters)}, 1)";

        public string PostgreSqlUpsert => $"""
            INSERT INTO {_table} AS stored ({_keyColumns}, {_revision}) VALUES ({string.Join(", ", _parameters)}, 1)
            ON CONFLICT ({_keyColumns}) DO UPDATE SET {_revision} = stored.{_revision} + 1
            """;

        // Existing rows take only a point UPDLOCK with REPEATABLEREAD (never HOLDLOCK range locks, which deadlock
        // concurrent disjoint-scope writers across rollbacks; REPEATABLEREAD also avoids SERIALIZABLE range locks while
        // the UPDATE runs under the session's isolation so stale SNAPSHOT callers raise 3960 or @held = 0). When the
        // row is absent, a per-key transaction-owned sp_getapplock serializes first writers of that exact scope before
        // re-checking, so a duplicate key never dooms a caller's transaction running with XACT_ABORT ON. The seeks keep
        // a plan compiled on an almost empty table from scanning rows other transactions hold.
        private string SqlServerUpsert => field ??= _BuildSqlServerUpsert();

        private string _BuildSqlServerUpsert() => $"""
            SET {_heldParameter} = 1;
            IF EXISTS (SELECT 1 FROM {_table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK) WHERE {Filter})
            BEGIN
                UPDATE stored SET {_revision} = {_revision} + 1 FROM {_table} AS stored WITH (FORCESEEK) WHERE {Filter};
                IF @@ROWCOUNT = 0 SET {_heldParameter} = 0;
            END
            ELSE
            BEGIN
                IF @@TRANCOUNT = 0 THROW 51004, N'This statement requires an active transaction on SQL Server.', 1;
                DECLARE @hfLockResource nvarchar(255) = {_SqlServerLockResource()};
                DECLARE @hfLockResult int, @hfLockError int, @hfLockMessage nvarchar(2048);
                EXEC @hfLockResult = sp_getapplock @Resource = @hfLockResource, @LockMode = N'Exclusive', @LockOwner = N'Transaction';
                IF @hfLockResult < 0 BEGIN SET @hfLockError = CASE @hfLockResult WHEN -3 THEN {SqlErrorCodes.SqlServer.ApplicationLockDeadlockVictim} WHEN -1 THEN {SqlErrorCodes.SqlServer.ApplicationLockTimeout} WHEN -2 THEN {SqlErrorCodes.SqlServer.ApplicationLockCanceled} ELSE 51000 END; SET @hfLockMessage = CASE @hfLockResult WHEN -3 THEN N'The application lock request was chosen as a deadlock victim.' WHEN -1 THEN N'The application lock request timed out.' WHEN -2 THEN N'The application lock request was canceled.' ELSE N'The application lock was not granted.' END; THROW @hfLockError, @hfLockMessage, 1; END;
                IF EXISTS (SELECT 1 FROM {_table} WITH (UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK) WHERE {Filter})
                BEGIN
                    UPDATE stored SET {_revision} = {_revision} + 1 FROM {_table} AS stored WITH (FORCESEEK) WHERE {Filter};
                    IF @@ROWCOUNT = 0 SET {_heldParameter} = 0;
                END
                ELSE
                    {Insert};
            END;
            """;

        // Matches SqlServerDialect's hf:key: resource formula on binary/case-sensitive scope columns so raw-SQL and EF
        // Core holds serialize on the same lock, while folding ASCII case on case-insensitive columns.
        private string _SqlServerLockResource()
        {
            // EF omits collations from the runtime model; the design-time model supplies the column collations.
            var designModel = Context.GetService<IDesignTimeModel>().Model;
            var designEntity = designModel.FindEntityType(_scopeType);
            var defaultCollation = designModel.GetCollation();
            var table = _table.Replace("'", "''", StringComparison.Ordinal);
            var signature = _keySignature.Replace("'", "''", StringComparison.Ordinal);
            var payload = string.Concat(
                _parameters.Select(
                    (parameter, index) =>
                    {
                        var collation = designEntity
                            ?.FindProperty(_key[index].Property.Name)
                            ?.GetTableColumnMappings()
                            .FirstOrDefault()
                            ?.Column.Collation
                            ?? defaultCollation;
                        var caseSensitive =
                            collation is not null
                            && (
                                collation.Contains("_BIN", StringComparison.OrdinalIgnoreCase)
                                || collation.Contains("_CS", StringComparison.OrdinalIgnoreCase)
                            );
                        var value = caseSensitive ? $"RTRIM({parameter})" : $"UPPER(RTRIM({parameter}))";

                        return $" + CONVERT(binary(4), ISNULL(DATALENGTH({value}), -1)) + ISNULL(CONVERT(varbinary(max), {value}), 0x)";
                    }
                )
            );

            return $"N'hf:key:' + CONVERT(nvarchar(64), HASHBYTES('SHA2_256', CONVERT(varbinary(max), N'{table}') + 0x00000000 + CONVERT(varbinary(max), N'{signature}') + 0x00000000{payload}), 2)";
        }

        // The mapped length rather than the option's value: an application may map its column wider. A column type the
        // application names replaces the length, and the type mapping then holds the size, if the type has one.
        public void EnsureFits(string[] scope, IReadOnlyList<string> lengthOptions)
        {
            for (var i = 0; i < scope.Length; i++)
            {
                var hasOwnType = _key[i].Property.FindAnnotation(RelationalAnnotationNames.ColumnType) is not null;

                if ((hasOwnType ? _key[i].TypeMapping.Size : _key[i].Property.GetMaxLength()) is int maxLength)
                {
                    RelationalColumnLength.EnsureFits(scope[i], maxLength, lengthOptions[i]);
                }
            }
        }

        public async Task<bool> ExecuteAsync(string sql, string[] scope, CancellationToken cancellationToken)
        {
            // Only creates the parameters; EF Core builds and runs its own command.
            await using var factory = Context.Database.GetDbConnection().CreateCommand();

            return await Context
                    .Database.ExecuteSqlRawAsync(sql, _Bind(factory, scope), cancellationToken)
                    .ConfigureAwait(false) > 0;
        }

        public async Task<bool> ExecuteSqlServerUpsertAsync(string[] scope, CancellationToken cancellationToken)
        {
            await using var factory = Context.Database.GetDbConnection().CreateCommand();
            var held = factory.CreateParameter();
            held.ParameterName = _heldParameter;
            held.DbType = DbType.Boolean;
            held.Direction = ParameterDirection.Output;

            await Context
                .Database.ExecuteSqlRawAsync(SqlServerUpsert, [.. _Bind(factory, scope), held], cancellationToken)
                .ConfigureAwait(false);

            return held.Value is true;
        }

        private IEnumerable<DbParameter> _Bind(DbCommand factory, string[] scope)
        {
            return _key.Select(
                (x, i) => x.TypeMapping.CreateParameter(factory, _parameters[i], scope[i], nullable: false)
            );
        }
    }
}
