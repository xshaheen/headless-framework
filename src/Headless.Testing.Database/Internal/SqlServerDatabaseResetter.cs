// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Text;

namespace Headless.Testing.Database.Internal;

#pragma warning disable CA2100 // SQL text is generated strictly from catalog-discovered bracket-quoted identifiers and static templates.
internal sealed class SqlServerDatabaseResetter : IDatabaseResetter
{
    private const int _TemporalProbeChunkSize = 200;

    // Database-scoped catalog queries (safe on shared SQL Server containers with logical per-database isolation).
    // temporal_type: 0 = regular, 1 = history table, 2 = system-versioned temporal table.
    private const string _DiscoverTablesSql = """
        SELECT
            s.name AS schema_name,
            t.name AS table_name,
            t.temporal_type,
            hs.name AS history_schema,
            ht.name AS history_table
        FROM sys.tables t
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        LEFT JOIN sys.tables ht ON ht.object_id = t.history_table_id
        LEFT JOIN sys.schemas hs ON hs.schema_id = ht.schema_id
        WHERE t.is_ms_shipped = 0
          AND t.temporal_type <> 1
        ORDER BY s.name, t.name;
        """;

    private const string _DiscoverForeignKeysSql = """
        SELECT
            cs.name AS child_schema,
            ct.name AS child_table,
            ps.name AS parent_schema,
            pt.name AS parent_table
        FROM sys.foreign_keys fk
        JOIN sys.tables ct ON ct.object_id = fk.parent_object_id
        JOIN sys.schemas cs ON cs.schema_id = ct.schema_id
        JOIN sys.tables pt ON pt.object_id = fk.referenced_object_id
        JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
        WHERE ct.is_ms_shipped = 0
          AND pt.is_ms_shipped = 0;
        """;

    private readonly string? _resetBatchSql;
    private readonly IReadOnlyList<TemporalTablePair> _temporalTables;
    private readonly IReadOnlyList<string> _temporalProbeBatches;
    private readonly TimeSpan? _commandTimeout;

    private SqlServerDatabaseResetter(
        string? resetBatchSql,
        IReadOnlyList<TemporalTablePair> temporalTables,
        TimeSpan? commandTimeout
    )
    {
        _resetBatchSql = resetBatchSql;
        _temporalTables = temporalTables;
        _temporalProbeBatches = _BuildTemporalProbeBatches(temporalTables);
        _commandTimeout = commandTimeout;
    }

    public static async Task<(IDatabaseResetter Resetter, IReadOnlyList<DatabaseTable> Tables)> CreateAsync(
        DbConnection connection,
        DatabaseResetOptions options,
        IReadOnlyList<DatabaseTable> preservedTables,
        CancellationToken cancellationToken
    )
    {
        var discovered = await _DiscoverTablesAsync(connection, options.CommandTimeout, cancellationToken)
            .ConfigureAwait(false);

        var discoveredTables = discovered.Select(static x => x.Table).ToList();
        var tablesToReset = DatabaseResetSupport.FilterTables(
            discoveredTables,
            options,
            preservedTables,
            StringComparer.OrdinalIgnoreCase,
            ignoreSchema: false
        );

        if (tablesToReset.Count == 0)
        {
            return (new SqlServerDatabaseResetter(resetBatchSql: null, [], options.CommandTimeout), []);
        }

        var resetSet = new HashSet<DatabaseTable>(
            tablesToReset,
            new TableGraph.DatabaseTableComparer(StringComparer.OrdinalIgnoreCase)
        );
        var temporalTables = new List<TemporalTablePair>();

        foreach (var entry in discovered)
        {
            if (entry.HistoryTable is { } history && resetSet.Contains(entry.Table))
            {
                temporalTables.Add(new TemporalTablePair(entry.Table, history));
            }
        }

        var foreignKeys = await _DiscoverForeignKeysAsync(connection, options.CommandTimeout, cancellationToken)
            .ConfigureAwait(false);
        var graph = TableGraph.Build(tablesToReset, foreignKeys, StringComparer.OrdinalIgnoreCase);

        var resetBatchSql = BuildResetBatchSql(graph.OrderedGroups);

        return (
            new SqlServerDatabaseResetter(resetBatchSql, temporalTables, options.CommandTimeout),
            graph.OrderedTables
        );
    }

    public async Task ResetAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (_resetBatchSql is null)
        {
            return;
        }

        List<TemporalTablePair>? dirtyTemporal = null;

        if (_temporalTables.Count > 0)
        {
            dirtyTemporal = await _FindDirtyTemporalTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        if (dirtyTemporal is not { Count: > 0 })
        {
            await _ExecuteDeleteTransactionAsync(connection, _resetBatchSql, cancellationToken).ConfigureAwait(false);
            return;
        }

        var disabledTemporal = new List<TemporalTablePair>(dirtyTemporal.Count);
        Exception? primaryFailure = null;

        try
        {
            foreach (var temporal in dirtyTemporal)
            {
                var quotedMain = _QuoteTable(temporal.Main);
                var mainLiteral = _StringLiteral(quotedMain);

                // Guard on live temporal state so a retry after an interrupted reset still succeeds and restores ON.
                await _ExecuteNonQueryAsync(
                        connection,
                        transaction: null,
                        $"IF OBJECTPROPERTY(OBJECT_ID(N{mainLiteral}), 'TableTemporalType') = 2 ALTER TABLE {quotedMain} SET (SYSTEM_VERSIONING = OFF);",
                        cancellationToken
                    )
                    .ConfigureAwait(false);
                disabledTemporal.Add(temporal);
            }

            var combinedSql = new StringBuilder(_resetBatchSql);

            foreach (var temporal in disabledTemporal)
            {
                var quotedHistory = _QuoteTable(temporal.History);
                combinedSql
                    .Append("IF EXISTS (SELECT 1 FROM ")
                    .Append(quotedHistory)
                    .Append(") DELETE FROM ")
                    .Append(quotedHistory)
                    .AppendLine(";");
            }

            await _ExecuteDeleteTransactionAsync(connection, combinedSql.ToString(), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            primaryFailure = ex;
            throw;
        }
        finally
        {
            // Restore SYSTEM_VERSIONING with CancellationToken.None so a cancelled or failed reset never leaves
            // system versioning disabled. If restoring fails after an earlier exception (for example on a broken
            // connection), preserve the original exception and attach the restore error in Exception.Data.
            if (disabledTemporal.Count > 0)
            {
                var restoreSql = new StringBuilder();

                foreach (var temporal in disabledTemporal)
                {
                    var quotedMain = _QuoteTable(temporal.Main);
                    var mainLiteral = _StringLiteral(quotedMain);
                    restoreSql
                        .Append("IF OBJECTPROPERTY(OBJECT_ID(N")
                        .Append(mainLiteral)
                        .Append("), 'TableTemporalType') = 0 ALTER TABLE ")
                        .Append(quotedMain)
                        .Append(" SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = ")
                        .Append(_QuoteTable(temporal.History))
                        .AppendLine("));");
                }

                try
                {
                    await _ExecuteNonQueryAsync(
                            connection,
                            transaction: null,
                            restoreSql.ToString(),
                            CancellationToken.None
                        )
                        .ConfigureAwait(false);
                }
                catch (Exception restoreEx) when (primaryFailure is not null)
                {
                    primaryFailure.Data["TemporalVersioningRestoreException"] = restoreEx;
                }
            }
        }
    }

    internal static string BuildResetBatchSql(IReadOnlyList<TableDeleteGroup> orderedGroups)
    {
        if (orderedGroups.Count == 0)
        {
            return string.Empty;
        }

        var sql = new StringBuilder("SET NOCOUNT ON;\n");

        foreach (var group in orderedGroups)
        {
            if (!group.IsCycle)
            {
                var quoted = _QuoteTable(group.Tables[0]);
                sql.Append("IF EXISTS (SELECT 1 FROM ")
                    .Append(quoted)
                    .Append(") DELETE FROM ")
                    .Append(quoted)
                    .AppendLine(";");
                continue;
            }

            // Gate cycle constraint relaxation on whether any table in the cycle actually holds rows, avoiding
            // Sch-M locks and plan recompilation when tests do not touch the cycle.
            sql.Append("IF ");

            for (var i = 0; i < group.Tables.Count; i++)
            {
                if (i > 0)
                {
                    sql.Append(" OR ");
                }

                sql.Append("EXISTS (SELECT 1 FROM ").Append(_QuoteTable(group.Tables[i])).Append(')');
            }

            sql.AppendLine();
            sql.AppendLine("BEGIN");

            foreach (var table in group.Tables)
            {
                sql.Append("    ALTER TABLE ").Append(_QuoteTable(table)).AppendLine(" NOCHECK CONSTRAINT ALL;");
            }

            foreach (var table in group.Tables)
            {
                sql.Append("    DELETE FROM ").Append(_QuoteTable(table)).AppendLine(";");
            }

            // WITH CHECK re-validates the constraint so sys.foreign_keys.is_not_trusted stays 0.
            foreach (var table in group.Tables)
            {
                sql.Append("    ALTER TABLE ")
                    .Append(_QuoteTable(table))
                    .AppendLine(" WITH CHECK CHECK CONSTRAINT ALL;");
            }

            sql.AppendLine("END");
        }

        return sql.ToString();
    }

    private async Task _ExecuteDeleteTransactionAsync(
        DbConnection connection,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await _ExecuteNonQueryAsync(connection, transaction, sql, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task _ExecuteNonQueryAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        DatabaseResetSupport.ApplyCommandTimeout(command, _commandTimeout);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<TemporalTablePair>> _FindDirtyTemporalTablesAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        var dirty = new List<TemporalTablePair>();

        foreach (var batchSql in _temporalProbeBatches)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = batchSql;
            DatabaseResetSupport.ApplyCommandTimeout(command, _commandTimeout);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                dirty.Add(_temporalTables[reader.GetInt32(0)]);
            }
        }

        return dirty;
    }

    private static List<string> _BuildTemporalProbeBatches(IReadOnlyList<TemporalTablePair> temporalTables)
    {
        if (temporalTables.Count == 0)
        {
            return [];
        }

        var batches = new List<string>((temporalTables.Count + _TemporalProbeChunkSize - 1) / _TemporalProbeChunkSize);

        for (var offset = 0; offset < temporalTables.Count; offset += _TemporalProbeChunkSize)
        {
            var end = Math.Min(offset + _TemporalProbeChunkSize, temporalTables.Count);
            var sql = new StringBuilder();

            for (var i = offset; i < end; i++)
            {
                if (i > offset)
                {
                    sql.Append(" UNION ALL ");
                }

                var pair = temporalTables[i];
                sql.Append(CultureInfo.InvariantCulture, $"SELECT {i} WHERE EXISTS (SELECT 1 FROM ")
                    .Append(_QuoteTable(pair.Main))
                    .Append(") OR EXISTS (SELECT 1 FROM ")
                    .Append(_QuoteTable(pair.History))
                    .Append(')');
            }

            sql.Append(';');
            batches.Add(sql.ToString());
        }

        return batches;
    }

    private static async Task<List<DiscoveredSqlServerTable>> _DiscoverTablesAsync(
        DbConnection connection,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        var tables = new List<DiscoveredSqlServerTable>();
        await using var command = connection.CreateCommand();
        command.CommandText = _DiscoverTablesSql;
        DatabaseResetSupport.ApplyCommandTimeout(command, commandTimeout);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var table = new DatabaseTable(reader.GetString(0), reader.GetString(1));
            var temporalType = reader.GetByte(2);
            var hasHistory =
                temporalType == 2
                && !await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false)
                && !await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false);
            DatabaseTable? history = hasHistory ? new DatabaseTable(reader.GetString(3), reader.GetString(4)) : null;

            tables.Add(new DiscoveredSqlServerTable(table, history));
        }

        return tables;
    }

    private static async Task<List<(DatabaseTable Child, DatabaseTable Parent)>> _DiscoverForeignKeysAsync(
        DbConnection connection,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        var relationships = new List<(DatabaseTable Child, DatabaseTable Parent)>();
        await using var command = connection.CreateCommand();
        command.CommandText = _DiscoverForeignKeysSql;
        DatabaseResetSupport.ApplyCommandTimeout(command, commandTimeout);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var child = new DatabaseTable(reader.GetString(0), reader.GetString(1));
            var parent = new DatabaseTable(reader.GetString(2), reader.GetString(3));
            relationships.Add((child, parent));
        }

        return relationships;
    }

    private static string _QuoteTable(DatabaseTable table)
    {
        return table.Schema is null
            ? _QuoteIdentifier(table.Name)
            : $"{_QuoteIdentifier(table.Schema)}.{_QuoteIdentifier(table.Name)}";
    }

    private static string _QuoteIdentifier(string identifier) =>
        "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static string _StringLiteral(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private readonly record struct DiscoveredSqlServerTable(DatabaseTable Table, DatabaseTable? HistoryTable);

    private readonly record struct TemporalTablePair(DatabaseTable Main, DatabaseTable History);
}
#pragma warning restore CA2100
