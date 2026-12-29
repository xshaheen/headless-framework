// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Text;

namespace Headless.Testing.Database.Internal;

#pragma warning disable CA2100 // SQL text is generated strictly from catalog-discovered quoted identifiers and static templates.
internal sealed class PostgreSqlDatabaseResetter : IDatabaseResetter
{
    private const string _DiscoverTablesSql = """
        SELECT n.nspname, c.relname, c.relkind
        FROM pg_catalog.pg_class c
        JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
        WHERE c.relkind IN ('r', 'p')
          AND NOT c.relispartition
          AND n.nspname <> 'pg_catalog'
          AND n.nspname <> 'information_schema'
          AND n.nspname NOT LIKE 'pg_toast%'
          AND n.nspname NOT LIKE 'pg_temp%'
          AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
          AND NOT EXISTS (
              SELECT 1
              FROM pg_catalog.pg_depend d
              WHERE d.classid = 'pg_catalog.pg_class'::regclass
                AND d.objid = c.oid
                AND d.deptype = 'e'
          )
        ORDER BY n.nspname, c.relname;
        """;

    private const string _DiscoverForeignKeysSql = """
        SELECT
            ns_child.nspname,
            cls_child.relname,
            ns_parent.nspname,
            cls_parent.relname,
            con.confdeltype = 'c' AS is_cascade_delete
        FROM pg_catalog.pg_constraint con
        JOIN pg_catalog.pg_class cls_child
          ON cls_child.oid = COALESCE(pg_catalog.pg_partition_root(con.conrelid), con.conrelid)
        JOIN pg_catalog.pg_namespace ns_child ON ns_child.oid = cls_child.relnamespace
        JOIN pg_catalog.pg_class cls_parent
          ON cls_parent.oid = COALESCE(pg_catalog.pg_partition_root(con.confrelid), con.confrelid)
        JOIN pg_catalog.pg_namespace ns_parent ON ns_parent.oid = cls_parent.relnamespace
        WHERE con.contype = 'f';
        """;

    private readonly string? _resetSql;
    private readonly TimeSpan? _commandTimeout;

    private PostgreSqlDatabaseResetter(string? resetSql, TimeSpan? commandTimeout)
    {
        _resetSql = resetSql;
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
        var partitionedTables = new HashSet<DatabaseTable>(
            discovered.Where(static x => x.IsPartitioned).Select(static x => x.Table),
            new TableGraph.DatabaseTableComparer(StringComparer.Ordinal)
        );

        var tablesToReset = DatabaseResetSupport.FilterTables(
            discoveredTables,
            options,
            preservedTables,
            StringComparer.Ordinal,
            ignoreSchema: false
        );

        if (tablesToReset.Count == 0)
        {
            return (new PostgreSqlDatabaseResetter(resetSql: null, options.CommandTimeout), []);
        }

        IReadOnlyList<DatabaseTable> orderedTables;

        if (options.PostgreSqlStrategy == PostgreSqlResetStrategy.ReplicaDelete)
        {
            // Replica-mode DELETE disables FK triggers for the transaction, so FK graph discovery is unnecessary.
            orderedTables = tablesToReset;
        }
        else
        {
            var foreignKeys = await _DiscoverForeignKeysAsync(connection, options.CommandTimeout, cancellationToken)
                .ConfigureAwait(false);
            var graph = TableGraph.Build(tablesToReset, foreignKeys, StringComparer.Ordinal);

            if (options.PostgreSqlStrategy == PostgreSqlResetStrategy.OrderedDelete && graph.CyclicalTables.Count > 0)
            {
                var names = string.Join(", ", graph.CyclicalTables.Select(static t => t.ToString()));
                throw new InvalidOperationException(
                    $"PostgreSQL {nameof(PostgreSqlResetStrategy.OrderedDelete)} cannot reset tables with a foreign-key cycle ({names}). "
                        + $"Use {nameof(PostgreSqlResetStrategy.ReplicaDelete)} or {nameof(PostgreSqlResetStrategy.DirtyTruncate)} instead."
                );
            }

            orderedTables = graph.OrderedTables;
        }

        var resetSql = BuildResetSql(orderedTables, options.PostgreSqlStrategy, partitionedTables);

        return (new PostgreSqlDatabaseResetter(resetSql, options.CommandTimeout), orderedTables);
    }

    public async Task ResetAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (_resetSql is null)
        {
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = _resetSql;
            DatabaseResetSupport.ApplyCommandTimeout(command, _commandTimeout);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildResetSql(
        IReadOnlyList<DatabaseTable> tables,
        PostgreSqlResetStrategy strategy,
        IReadOnlySet<DatabaseTable>? partitionedTables = null
    )
    {
        if (tables.Count == 0)
        {
            return string.Empty;
        }

        // Prefix plain tables (relkind = 'r') with ONLY so classic PostgreSQL table inheritance does not cascade
        // probes/deletes/truncates into preserved child tables; partitioned tables (relkind = 'p') cannot use ONLY.
        var targets = new string[tables.Count];

        for (var i = 0; i < tables.Count; i++)
        {
            var table = tables[i];
            var quoted = _QuoteTable(table);
            targets[i] = partitionedTables?.Contains(table) == true ? quoted : "ONLY " + quoted;
        }

        var tag = _ChooseDollarQuoteTag(targets);

        return strategy switch
        {
            PostgreSqlResetStrategy.ReplicaDelete => _BuildReplicaDeleteScript(targets, tag),
            PostgreSqlResetStrategy.DirtyTruncate => _BuildDirtyTruncateScript(targets, tag),
            PostgreSqlResetStrategy.OrderedDelete => _BuildOrderedDeleteScript(targets, tag),
            _ => throw new ArgumentOutOfRangeException(
                nameof(strategy),
                strategy,
                "Unsupported PostgreSQL reset strategy."
            ),
        };
    }

    private static string _BuildReplicaDeleteScript(string[] quotedTables, string tag)
    {
        var sql = new StringBuilder();
        sql.Append("DO ").AppendLine(tag);
        sql.AppendLine("DECLARE");
        sql.AppendLine("    dirty text[];");
        sql.AppendLine("    tbl text;");
        sql.AppendLine("BEGIN");

        // See every row before deleting; a role restricted by RLS fails loudly with 42501 instead of skipping rows.
        sql.AppendLine("    SET LOCAL row_security = off;");
        _AppendDirtyProbeAssignment(sql, quotedTables);
        sql.AppendLine("    IF cardinality(dirty) > 0 THEN");

        // Flip session_replication_role only when at least one table holds rows, avoiding unnecessary plan-cache
        // invalidation on clean resets while bypassing FK triggers and avoiding ACCESS EXCLUSIVE locks on dirty resets.
        sql.AppendLine("        SET LOCAL session_replication_role = replica;");
        sql.AppendLine("        FOREACH tbl IN ARRAY dirty LOOP");
        sql.AppendLine("            EXECUTE 'DELETE FROM ' || tbl;");
        sql.AppendLine("        END LOOP;");
        sql.AppendLine("    END IF;");
        sql.AppendLine("END");
        sql.Append(tag).AppendLine(";");

        return sql.ToString();
    }

    private static string _BuildDirtyTruncateScript(string[] quotedTables, string tag)
    {
        var sql = new StringBuilder();
        sql.Append("DO ").AppendLine(tag);
        sql.AppendLine("DECLARE");
        sql.AppendLine("    dirty text[];");
        sql.AppendLine("BEGIN");

        // See every row the truncate would remove; a role restricted by RLS fails loudly instead of passing as clean.
        sql.AppendLine("    SET LOCAL row_security = off;");

        // Take ACCESS EXCLUSIVE locks in deterministic order before probing so no concurrent writer can sneak a row
        // between the check and commit, and callers observe consistent lock-wait semantics across all owned tables.
        sql.Append("    LOCK TABLE ").AppendJoin(", ", quotedTables).AppendLine(" IN ACCESS EXCLUSIVE MODE;");
        _AppendDirtyProbeAssignment(sql, quotedTables);
        sql.AppendLine("    IF cardinality(dirty) > 0 THEN");
        sql.AppendLine("        EXECUTE 'TRUNCATE TABLE ' || array_to_string(dirty, ', ') || ' CASCADE';");
        sql.AppendLine("    END IF;");
        sql.AppendLine("END");
        sql.Append(tag).AppendLine(";");

        return sql.ToString();
    }

    private static string _BuildOrderedDeleteScript(string[] quotedTables, string tag)
    {
        var sql = new StringBuilder();
        sql.Append("DO ").AppendLine(tag);
        sql.AppendLine("BEGIN");
        sql.AppendLine("    SET LOCAL row_security = off;");

        foreach (var table in quotedTables)
        {
            sql.Append("    IF EXISTS (SELECT 1 FROM ")
                .Append(table)
                .Append(") THEN DELETE FROM ")
                .Append(table)
                .AppendLine("; END IF;");
        }

        sql.AppendLine("END");
        sql.Append(tag).AppendLine(";");

        return sql.ToString();
    }

    private static void _AppendDirtyProbeAssignment(StringBuilder sql, string[] quotedTables)
    {
        sql.AppendLine("    dirty := array_remove(ARRAY[");

        for (var i = 0; i < quotedTables.Length; i++)
        {
            var table = quotedTables[i];
            sql.Append("        CASE WHEN EXISTS (SELECT 1 FROM ")
                .Append(table)
                .Append(") THEN ")
                .Append(_StringLiteral(table))
                .Append(" END")
                .AppendLine(i < quotedTables.Length - 1 ? "," : "");
        }

        sql.AppendLine("    ]::text[], NULL);");
    }

    private static async Task<List<(DatabaseTable Table, bool IsPartitioned)>> _DiscoverTablesAsync(
        DbConnection connection,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        var tables = new List<(DatabaseTable Table, bool IsPartitioned)>();
        await using var command = connection.CreateCommand();
        command.CommandText = _DiscoverTablesSql;
        DatabaseResetSupport.ApplyCommandTimeout(command, commandTimeout);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var kind = Convert.ToString(reader.GetValue(2), CultureInfo.InvariantCulture);
            var isPartitioned = string.Equals(kind, "p", StringComparison.Ordinal);
            tables.Add((new DatabaseTable(reader.GetString(0), reader.GetString(1)), isPartitioned));
        }

        return tables;
    }

    private static async Task<List<TableForeignKey>> _DiscoverForeignKeysAsync(
        DbConnection connection,
        TimeSpan? commandTimeout,
        CancellationToken cancellationToken
    )
    {
        var relationships = new List<TableForeignKey>();
        await using var command = connection.CreateCommand();
        command.CommandText = _DiscoverForeignKeysSql;
        DatabaseResetSupport.ApplyCommandTimeout(command, commandTimeout);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var child = new DatabaseTable(reader.GetString(0), reader.GetString(1));
            var parent = new DatabaseTable(reader.GetString(2), reader.GetString(3));
            var isCascadeDelete = reader.GetBoolean(4);
            relationships.Add(new TableForeignKey(child, parent, isCascadeDelete));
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
        "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string _StringLiteral(string value) =>
        "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string _ChooseDollarQuoteTag(string[] quotedTables)
    {
        var candidate = "$headless_reset$";
        var suffix = 0;

        while (quotedTables.Any(t => t.Contains(candidate, StringComparison.Ordinal)))
        {
            candidate = string.Create(CultureInfo.InvariantCulture, $"$headless_reset_{++suffix}$");
        }

        return candidate;
    }
}
#pragma warning restore CA2100
