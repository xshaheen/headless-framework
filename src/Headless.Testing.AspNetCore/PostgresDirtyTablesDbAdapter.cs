// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Respawn;
using Respawn.Graph;

namespace Headless.Testing.AspNetCore;

/// <summary>
/// Builds the PostgreSQL reset as one <c>DO</c> block that truncates only the tables holding rows. Every other
/// statement (table and relationship discovery, reseeding) is <see cref="DbAdapter.Postgres"/>'s own, so both adapters
/// reset the same set of tables.
/// </summary>
internal sealed class PostgresDirtyTablesDbAdapter : IDbAdapter
{
    private const char _Quote = '"';

    // A tag no generated table name can close early: names are quoted identifiers, never dollar-quoted text.
    private const string _BodyTag = "$headless_reset$";

    private static readonly IDbAdapter _Postgres = DbAdapter.Postgres;

    public string BuildTableCommandText(RespawnerOptions options) => _Postgres.BuildTableCommandText(options);

    public string BuildTemporalTableCommandText(RespawnerOptions options) =>
        _Postgres.BuildTemporalTableCommandText(options);

    public string BuildRelationshipCommandText(RespawnerOptions options) =>
        _Postgres.BuildRelationshipCommandText(options);

    public string BuildReseedSql(IEnumerable<Table> tablesToDelete) => _Postgres.BuildReseedSql(tablesToDelete);

    public string BuildTurnOffSystemVersioningCommandText(IEnumerable<TemporalTable> tablesToTurnOffSystemVersioning) =>
        _Postgres.BuildTurnOffSystemVersioningCommandText(tablesToTurnOffSystemVersioning);

    public string BuildTurnOnSystemVersioningCommandText(IEnumerable<TemporalTable> tablesToTurnOnSystemVersioning) =>
        _Postgres.BuildTurnOnSystemVersioningCommandText(tablesToTurnOnSystemVersioning);

    public Task<bool> CheckSupportsTemporalTables(DbConnection connection) =>
        _Postgres.CheckSupportsTemporalTables(connection);

    public bool RequiresStatementsToBeExecutedIndividually() => _Postgres.RequiresStatementsToBeExecutedIndividually();

    public string BuildDeleteCommandText(GraphBuilder builder, RespawnerOptions options)
    {
        // A caller-formatted statement per table has no batched form to preserve, so it keeps Respawn's own script.
        if (options.FormatDeleteStatement is not null || builder.ToDelete.Count == 0)
        {
            return _Postgres.BuildDeleteCommandText(builder, options);
        }

        var tables = builder.ToDelete.Select(static table => table.GetFullName(_Quote)).ToList();
        var cyclicalParents = builder
            .CyclicalTableRelationships.Select(static relationship => relationship.ParentTable.GetFullName(_Quote))
            .ToList();

        var sql = new StringBuilder();
        sql.Append("DO ").AppendLine(_BodyTag);
        sql.AppendLine("DECLARE dirty text[];");
        sql.AppendLine("BEGIN");

        // The check below must see every row the truncate would remove. Off, a policy that would hide rows raises an
        // error instead of passing a non-empty table as clean; table owners and superusers are unaffected.
        sql.AppendLine("    SET LOCAL row_security = off;");

        // The locks TRUNCATE takes, in the order it takes them, held until the reset's transaction ends, so a table
        // that is not truncated is still waited for and cannot gain a row between the check and the commit.
        sql.Append("    LOCK TABLE ").AppendJoin(", ", tables).AppendLine(" IN ACCESS EXCLUSIVE MODE;");

        sql.AppendLine("    dirty := array_remove(ARRAY[");

        for (var i = 0; i < tables.Count; i++)
        {
            var table = tables[i];
            sql.Append("        CASE WHEN EXISTS (SELECT 1 FROM ")
                .Append(table)
                .Append(") THEN ")
                .Append(_Literal(table))
                .Append(" END")
                .AppendLine(i < tables.Count - 1 ? "," : "");
        }

        sql.AppendLine("    ]::text[], NULL);");
        sql.AppendLine("    IF cardinality(dirty) > 0 THEN");

        // Respawn's PostgreSQL script disables the triggers of every cyclical parent around its truncate; keep that.
        foreach (var parent in cyclicalParents)
        {
            sql.Append("        ALTER TABLE ").Append(parent).AppendLine(" DISABLE TRIGGER ALL;");
        }

        sql.AppendLine("        EXECUTE 'TRUNCATE TABLE ' || array_to_string(dirty, ', ') || ' CASCADE';");

        foreach (var parent in cyclicalParents)
        {
            sql.Append("        ALTER TABLE ").Append(parent).AppendLine(" ENABLE TRIGGER ALL;");
        }

        sql.AppendLine("    END IF;");
        sql.AppendLine("END");
        sql.Append(_BodyTag).AppendLine(";");

        return sql.ToString();
    }

    private static string _Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
