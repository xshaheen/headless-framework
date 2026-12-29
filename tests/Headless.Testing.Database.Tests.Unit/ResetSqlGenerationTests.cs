// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Database;
using Headless.Testing.Database.Internal;
using Headless.Testing.Tests;

namespace Tests;

public sealed class ResetSqlGenerationTests : TestBase
{
    [Fact]
    public void should_build_postgres_replica_delete_script_with_probe_before_replica_role()
    {
        var tables = new[]
        {
            new DatabaseTable("app", "orders"),
            new DatabaseTable("app", "weird\"name$headless_reset$"),
        };

        var sql = PostgreSqlDatabaseResetter.BuildResetSql(
            tables,
            PostgreSqlResetStrategy.ReplicaDelete,
            partitionedTables: new HashSet<DatabaseTable>([new DatabaseTable("app", "orders")])
        );

        sql.Should().Contain("$headless_reset_1$");
        sql.Should().Contain("SET LOCAL row_security = off;");
        sql.Should().Contain("IF cardinality(dirty) > 0 THEN");
        sql.Should().Contain("SET LOCAL session_replication_role = replica;");
        sql.Should().Contain("SELECT 1 FROM \"app\".\"orders\"");
        sql.Should().NotContain("ONLY \"app\".\"orders\"");
        sql.Should().Contain("ONLY \"app\".\"weird\"\"name$headless_reset$\"");
        sql.IndexOf("dirty := array_remove", StringComparison.Ordinal)
            .Should()
            .BeLessThan(sql.IndexOf("session_replication_role = replica", StringComparison.Ordinal));
    }

    [Fact]
    public void should_build_postgres_dirty_truncate_and_ordered_delete_scripts()
    {
        var tables = new[] { new DatabaseTable("app", "order_lines"), new DatabaseTable("app", "orders") };

        var truncateSql = PostgreSqlDatabaseResetter.BuildResetSql(tables, PostgreSqlResetStrategy.DirtyTruncate);
        truncateSql
            .Should()
            .Contain("LOCK TABLE ONLY \"app\".\"order_lines\", ONLY \"app\".\"orders\" IN ACCESS EXCLUSIVE MODE;")
            .And.Contain("TRUNCATE TABLE ")
            .And.NotContain("session_replication_role");

        var orderedSql = PostgreSqlDatabaseResetter.BuildResetSql(tables, PostgreSqlResetStrategy.OrderedDelete);
        orderedSql
            .Should()
            .Contain("SET LOCAL row_security = off;")
            .And.Contain(
                "IF EXISTS (SELECT 1 FROM ONLY \"app\".\"order_lines\") THEN DELETE FROM ONLY \"app\".\"order_lines\"; END IF;"
            )
            .And.NotContain("session_replication_role")
            .And.NotContain("ACCESS EXCLUSIVE");
    }

    [Fact]
    public void should_build_sql_server_batch_with_targeted_cycle_constraints_and_bracket_escaping()
    {
        var cycleA = new DatabaseTable("app", "cycle_a");
        var cycleB = new DatabaseTable("app", "cycle_b");
        var groups = new[]
        {
            new TableDeleteGroup([new DatabaseTable("app", "order]lines")], IsCycle: false),
            new TableDeleteGroup([cycleA, cycleB], IsCycle: true),
        };
        IReadOnlyList<IReadOnlyList<SqlServerDatabaseResetter.SqlServerCycleConstraint>> constraints =
        [
            [],
            [new(cycleA, "FK_a_b_trusted", IsNotTrusted: false), new(cycleB, "FK_b]a_untrusted", IsNotTrusted: true)],
        ];

        var sql = SqlServerDatabaseResetter.BuildResetBatchSql(groups, constraints);

        sql.Should().Contain("IF EXISTS (SELECT 1 FROM [app].[order]]lines]) DELETE FROM [app].[order]]lines];");
        sql.Should().Contain("IF EXISTS (SELECT 1 FROM [app].[cycle_a]) OR EXISTS (SELECT 1 FROM [app].[cycle_b])");
        sql.Should().Contain("ALTER TABLE [app].[cycle_a] NOCHECK CONSTRAINT [FK_a_b_trusted];");
        sql.Should().Contain("ALTER TABLE [app].[cycle_b] NOCHECK CONSTRAINT [FK_b]]a_untrusted];");
        sql.Should().Contain("ALTER TABLE [app].[cycle_a] WITH CHECK CHECK CONSTRAINT [FK_a_b_trusted];");
        sql.Should().Contain("ALTER TABLE [app].[cycle_b] WITH NOCHECK CHECK CONSTRAINT [FK_b]]a_untrusted];");
        sql.Should().NotContain("CONSTRAINT ALL");
    }

    [Fact]
    public void should_build_sql_server_temporal_restore_sql_with_and_without_retention_period()
    {
        var pairs = new[]
        {
            new SqlServerDatabaseResetter.TemporalTablePair(
                new DatabaseTable("app", "infinite_items"),
                new DatabaseTable("app", "infinite_items_history")
            ),
            new SqlServerDatabaseResetter.TemporalTablePair(
                new DatabaseTable("app", "retained_items"),
                new DatabaseTable("app", "retained_items_history"),
                HistoryRetentionPeriod: 6,
                HistoryRetentionPeriodUnit: "MONTH"
            ),
        };

        var sql = SqlServerDatabaseResetter.BuildTemporalRestoreSql(pairs);

        sql.Should()
            .Contain(
                "ALTER TABLE [app].[infinite_items] SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [app].[infinite_items_history]));"
            )
            .And.Contain(
                "ALTER TABLE [app].[retained_items] SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [app].[retained_items_history], HISTORY_RETENTION_PERIOD = 6 MONTH));"
            );
    }

    [Fact]
    public void should_chunk_sqlite_probe_batches_below_compound_select_limit()
    {
        var tables = Enumerable.Range(0, 600).Select(i => $"\"t_{i}\"").ToArray();

        var batches = SqliteDatabaseResetter.BuildProbeBatches(tables);

        batches.Should().HaveCount(3);
        batches[0].Should().Contain("SELECT 0 WHERE EXISTS").And.Contain("SELECT 249 WHERE EXISTS");
        batches[1].Should().Contain("SELECT 250 WHERE EXISTS").And.Contain("SELECT 499 WHERE EXISTS");
        batches[2].Should().Contain("SELECT 500 WHERE EXISTS").And.Contain("SELECT 599 WHERE EXISTS");
    }

    [Fact]
    public void should_reject_default_uninitialized_database_table_in_tables_to_preserve()
    {
        var discovered = new[] { new DatabaseTable("app", "orders") };
        var options = new DatabaseResetOptions { TablesToPreserve = [default] };

        var act = () =>
            DatabaseResetSupport.FilterTables(
                discovered,
                options,
                options.TablesToPreserve,
                StringComparer.Ordinal,
                ignoreSchema: false
            );

        act.Should().ThrowExactly<ArgumentException>().WithMessage("*default DatabaseTable*");
    }

    [Fact]
    public void should_apply_schema_inclusion_exclusion_table_filter_and_preservation_rules()
    {
        var discovered = new[]
        {
            new DatabaseTable("tenant_a", "orders"),
            new DatabaseTable("tenant_a", "ref_data"),
            new DatabaseTable("tenant_a", "prefix_items"),
            new DatabaseTable("tenant_b", "orders"),
            new DatabaseTable("shared", "countries"),
        };

        var options = new DatabaseResetOptions
        {
            SchemasToInclude = ["tenant_a", "shared"],
            SchemasToExclude = ["shared"], // exclude wins over include
            TablesToPreserve = [new DatabaseTable("ref_data")],
            TableFilter = t => t.Name.StartsWith("prefix_", StringComparison.Ordinal),
        };

        var filtered = DatabaseResetSupport.FilterTables(
            discovered,
            options,
            options.TablesToPreserve,
            StringComparer.Ordinal,
            ignoreSchema: false
        );

        filtered.Should().Equal([new DatabaseTable("tenant_a", "prefix_items")]);
    }
}
