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
            ht.name AS history_table,
            t.history_retention_period,
            t.history_retention_period_unit_desc
        FROM sys.tables t
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        LEFT JOIN sys.tables ht ON ht.object_id = t.history_table_id
        LEFT JOIN sys.schemas hs ON hs.schema_id = ht.schema_id
        WHERE t.is_ms_shipped = 0
          AND t.temporal_type <> 1
        ORDER BY s.name, t.name;
        """;

    // Filter out already-disabled foreign keys: they are not enforced on DELETE and must neither create fake cycles
    // nor be re-enabled by cycle constraint relaxation.
    private const string _DiscoverForeignKeysSql = """
        SELECT
            cs.name AS child_schema,
            ct.name AS child_table,
            ps.name AS parent_schema,
            pt.name AS parent_table,
            fk.delete_referential_action,
            fk.name AS constraint_name,
            fk.is_not_trusted
        FROM sys.foreign_keys fk
        JOIN sys.tables ct ON ct.object_id = fk.parent_object_id
        JOIN sys.schemas cs ON cs.schema_id = ct.schema_id
        JOIN sys.tables pt ON pt.object_id = fk.referenced_object_id
        JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
        WHERE ct.is_ms_shipped = 0
          AND pt.is_ms_shipped = 0
          AND fk.is_disabled = 0
        ORDER BY cs.name, ct.name, fk.name;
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

        // Use Ordinal over catalog-returned identifiers: both sys.tables and sys.foreign_keys return exact casing, so
        // Ordinal avoids colliding distinct tables on case-sensitive collations while still matching on CI databases.
        var tableComparer = new TableGraph.DatabaseTableComparer(StringComparer.Ordinal);
        var resetSet = new HashSet<DatabaseTable>(tablesToReset, tableComparer);
        var temporalTables = new List<TemporalTablePair>();

        foreach (var entry in discovered)
        {
            if (entry.HistoryTable is { } history && resetSet.Contains(entry.Table))
            {
                temporalTables.Add(
                    new TemporalTablePair(
                        entry.Table,
                        history,
                        entry.HistoryRetentionPeriod,
                        entry.HistoryRetentionPeriodUnit
                    )
                );
            }
        }

        var discoveredForeignKeys = await _DiscoverForeignKeysAsync(
                connection,
                options.CommandTimeout,
                cancellationToken
            )
            .ConfigureAwait(false);
        var graphEdges = discoveredForeignKeys.ConvertAll(static fk => fk.Edge);
        var graph = TableGraph.Build(tablesToReset, graphEdges, StringComparer.Ordinal);

        var resetBatchSql = BuildResetBatchSql(
            graph.OrderedGroups,
            _BuildCycleConstraints(graph.OrderedGroups, discoveredForeignKeys, graphEdges, resetSet, tableComparer)
        );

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

                // Track before executing OFF so an interrupted DDL call (for example client-side timeout or
                // cancellation after SQL Server applied OFF) still restores SYSTEM_VERSIONING = ON in finally.
                disabledTemporal.Add(temporal);

                // Guard on live temporal state so a retry after an interrupted reset still succeeds and restores ON.
                await _ExecuteNonQueryAsync(
                        connection,
                        transaction: null,
                        $"IF OBJECTPROPERTY(OBJECT_ID(N{mainLiteral}), 'TableTemporalType') = 2 ALTER TABLE {quotedMain} SET (SYSTEM_VERSIONING = OFF);",
                        cancellationToken
                    )
                    .ConfigureAwait(false);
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
                var restoreSql = BuildTemporalRestoreSql(disabledTemporal);

                try
                {
                    await _ExecuteNonQueryAsync(connection, transaction: null, restoreSql, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception restoreEx) when (primaryFailure is not null)
                {
                    primaryFailure.Data["TemporalVersioningRestoreException"] = restoreEx;
                }
            }
        }
    }

    internal static string BuildTemporalRestoreSql(IReadOnlyList<TemporalTablePair> temporalTables)
    {
        var restoreSql = new StringBuilder();

        foreach (var temporal in temporalTables)
        {
            var quotedMain = _QuoteTable(temporal.Main);
            var mainLiteral = _StringLiteral(quotedMain);
            restoreSql
                .Append("IF OBJECTPROPERTY(OBJECT_ID(N")
                .Append(mainLiteral)
                .Append("), 'TableTemporalType') = 0 ALTER TABLE ")
                .Append(quotedMain)
                .Append(" SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = ")
                .Append(_QuoteTable(temporal.History));

            if (
                temporal.HistoryRetentionPeriod is > 0 and var period
                && temporal.HistoryRetentionPeriodUnit is { } unit
            )
            {
                restoreSql.Append(CultureInfo.InvariantCulture, $", HISTORY_RETENTION_PERIOD = {period} ").Append(unit);
            }

            restoreSql.AppendLine("));");
        }

        return restoreSql.ToString();
    }

    internal static string BuildResetBatchSql(
        IReadOnlyList<TableDeleteGroup> orderedGroups,
        IReadOnlyList<IReadOnlyList<SqlServerCycleConstraint>>? cycleConstraints = null
    )
    {
        if (orderedGroups.Count == 0)
        {
            return string.Empty;
        }

        var sql = new StringBuilder("SET NOCOUNT ON;\n");

        for (var groupIndex = 0; groupIndex < orderedGroups.Count; groupIndex++)
        {
            var group = orderedGroups[groupIndex];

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

            var constraints =
                cycleConstraints is not null && groupIndex < cycleConstraints.Count ? cycleConstraints[groupIndex] : [];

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

            // Disable only the enabled in-cycle foreign-key constraints so disabled constraints and CHECK constraints
            // keep their original schema state.
            foreach (var constraint in constraints)
            {
                sql.Append("    ALTER TABLE ")
                    .Append(_QuoteTable(constraint.Table))
                    .Append(" NOCHECK CONSTRAINT ")
                    .Append(_QuoteIdentifier(constraint.ConstraintName))
                    .AppendLine(";");
            }

            foreach (var table in group.Tables)
            {
                sql.Append("    DELETE FROM ").Append(_QuoteTable(table)).AppendLine(";");
            }

            // Re-enable each constraint with its original trust flag (WITH CHECK for trusted, WITH NOCHECK for
            // previously untrusted).
            foreach (var constraint in constraints)
            {
                sql.Append("    ALTER TABLE ")
                    .Append(_QuoteTable(constraint.Table))
                    .Append(
                        constraint.IsNotTrusted ? " WITH NOCHECK CHECK CONSTRAINT " : " WITH CHECK CHECK CONSTRAINT "
                    )
                    .Append(_QuoteIdentifier(constraint.ConstraintName))
                    .AppendLine(";");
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
                var quotedMain = _QuoteTable(pair.Main);
                var mainLiteral = _StringLiteral(quotedMain);

                // Also select temporal tables whose SYSTEM_VERSIONING was left OFF (TableTemporalType = 0) after an
                // interrupted earlier attempt, even when both main and history tables are already empty.
                sql.Append(CultureInfo.InvariantCulture, $"SELECT {i} WHERE EXISTS (SELECT 1 FROM ")
                    .Append(quotedMain)
                    .Append(") OR EXISTS (SELECT 1 FROM ")
                    .Append(_QuoteTable(pair.History))
                    .Append(") OR OBJECTPROPERTY(OBJECT_ID(N")
                    .Append(mainLiteral)
                    .Append("), 'TableTemporalType') = 0");
            }

            sql.Append(';');
            batches.Add(sql.ToString());
        }

        return batches;
    }

    private static List<IReadOnlyList<SqlServerCycleConstraint>> _BuildCycleConstraints(
        IReadOnlyList<TableDeleteGroup> orderedGroups,
        IReadOnlyList<DiscoveredSqlServerForeignKey> foreignKeys,
        IReadOnlyList<TableForeignKey> graphEdges,
        IReadOnlySet<DatabaseTable> resetSet,
        TableGraph.DatabaseTableComparer tableComparer
    )
    {
        var result = new List<IReadOnlyList<SqlServerCycleConstraint>>(orderedGroups.Count);

        foreach (var group in orderedGroups)
        {
            if (!group.IsCycle)
            {
                result.Add([]);
                continue;
            }

            var groupSet = new HashSet<DatabaseTable>(group.Tables, tableComparer);
            var cascadeAffected = TableGraph.FindCascadeAffectedNonResettableTables(
                group.Tables,
                graphEdges,
                resetSet,
                StringComparer.Ordinal
            );
            var constraints = new List<SqlServerCycleConstraint>();

            foreach (var fk in foreignKeys)
            {
                if (!groupSet.Contains(fk.Edge.Child) || tableComparer.Equals(fk.Edge.Child, fk.Edge.Parent))
                {
                    continue;
                }

                if (groupSet.Contains(fk.Edge.Parent) || cascadeAffected.Contains(fk.Edge.Parent))
                {
                    constraints.Add(new SqlServerCycleConstraint(fk.Edge.Child, fk.ConstraintName, fk.IsNotTrusted));
                }
            }

            result.Add(constraints);
        }

        return result;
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

            int? retentionPeriod = null;
            string? retentionUnit = null;

            if (
                hasHistory
                && !await reader.IsDBNullAsync(5, cancellationToken).ConfigureAwait(false)
                && !await reader.IsDBNullAsync(6, cancellationToken).ConfigureAwait(false)
            )
            {
                var period = reader.GetInt32(5);
                var unit = _NormalizeRetentionUnit(reader.GetString(6));

                if (period > 0 && unit is not null)
                {
                    retentionPeriod = period;
                    retentionUnit = unit;
                }
            }

            tables.Add(new DiscoveredSqlServerTable(table, history, retentionPeriod, retentionUnit));
        }

        return tables;
    }

    private static string? _NormalizeRetentionUnit(string rawUnit)
    {
        return rawUnit.ToUpperInvariant() switch
        {
            "DAY" or "DAYS" => "DAY",
            "WEEK" or "WEEKS" => "WEEK",
            "MONTH" or "MONTHS" => "MONTH",
            "YEAR" or "YEARS" => "YEAR",
            _ => null,
        };
    }

    private static async Task<List<DiscoveredSqlServerForeignKey>> _DiscoverForeignKeysAsync(
        DbConnection connection,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        var relationships = new List<DiscoveredSqlServerForeignKey>();
        await using var command = connection.CreateCommand();
        command.CommandText = _DiscoverForeignKeysSql;
        DatabaseResetSupport.ApplyCommandTimeout(command, commandTimeout);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var child = new DatabaseTable(reader.GetString(0), reader.GetString(1));
            var parent = new DatabaseTable(reader.GetString(2), reader.GetString(3));
            // sys.foreign_keys.delete_referential_action: 0 = NO_ACTION, 1 = CASCADE, 2 = SET_NULL, 3 = SET_DEFAULT.
            var isCascadeDelete = reader.GetByte(4) == 1;
            var constraintName = reader.GetString(5);
            var isNotTrusted = reader.GetBoolean(6);

            relationships.Add(
                new DiscoveredSqlServerForeignKey(
                    new TableForeignKey(child, parent, isCascadeDelete),
                    constraintName,
                    isNotTrusted
                )
            );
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

    private readonly record struct DiscoveredSqlServerTable(
        DatabaseTable Table,
        DatabaseTable? HistoryTable,
        int? HistoryRetentionPeriod,
        string? HistoryRetentionPeriodUnit
    );

    private readonly record struct DiscoveredSqlServerForeignKey(
        TableForeignKey Edge,
        string ConstraintName,
        bool IsNotTrusted
    );

    internal readonly record struct SqlServerCycleConstraint(
        DatabaseTable Table,
        string ConstraintName,
        bool IsNotTrusted
    );

    internal readonly record struct TemporalTablePair(
        DatabaseTable Main,
        DatabaseTable History,
        int? HistoryRetentionPeriod = null,
        string? HistoryRetentionPeriodUnit = null
    );
}
#pragma warning restore CA2100
