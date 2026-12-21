// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Hosting.Schema;
using Headless.Sql.Sqlite;
using Headless.Testing.Database;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SqliteResetTests : TestBase
{
    [Fact]
    public async Task should_reset_dirty_tables_and_real_foreign_key_cycles_while_restoring_foreign_keys_pragma()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(
            connection,
            """
            PRAGMA foreign_keys = ON;
            CREATE TABLE "__EFMigrationsHistory" ("MigrationId" TEXT PRIMARY KEY, "ProductVersion" TEXT NOT NULL);
            CREATE TABLE "headless_schema_history" (feature TEXT PRIMARY KEY);
            CREATE TABLE "countries" (code TEXT PRIMARY KEY);
            CREATE TABLE "orders" (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL);
            CREATE TABLE "order_lines" (id INTEGER PRIMARY KEY AUTOINCREMENT, order_id INTEGER NOT NULL REFERENCES "orders"(id));
            CREATE TABLE "left_side" (id INTEGER PRIMARY KEY, right_id INTEGER REFERENCES "right_side"(id));
            CREATE TABLE "right_side" (id INTEGER PRIMARY KEY, left_id INTEGER REFERENCES "left_side"(id));
            INSERT INTO "__EFMigrationsHistory" VALUES ('20260101_Init', '10.0.0');
            INSERT INTO "headless_schema_history" VALUES ('Features');
            INSERT INTO "countries" VALUES ('EG'), ('SA');
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions { TablesToPreserve = [new DatabaseTable("countries")] },
            AbortToken
        );

        await _ExecuteAsync(
            connection,
            """
            INSERT INTO "orders" (name) VALUES ('a'), ('b');
            INSERT INTO "order_lines" (order_id) SELECT id FROM "orders";
            INSERT INTO "left_side" VALUES (1, NULL);
            INSERT INTO "right_side" VALUES (1, 1);
            UPDATE "left_side" SET right_id = 1;
            """
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "orders")).Should().Be(0);
        (await _CountAsync(connection, "order_lines")).Should().Be(0);
        (await _CountAsync(connection, "left_side")).Should().Be(0);
        (await _CountAsync(connection, "right_side")).Should().Be(0);
        (await _CountAsync(connection, "countries")).Should().Be(2);
        (await _CountAsync(connection, "__EFMigrationsHistory")).Should().Be(1);
        (await _CountAsync(connection, "headless_schema_history")).Should().Be(1);

        // Foreign keys must stay enabled after reset and pass integrity check.
        (await _ScalarLongAsync(connection, "PRAGMA foreign_keys;")).Should().Be(1);
        await using (var checkCmd = connection.CreateCommand())
        {
            checkCmd.CommandText = "PRAGMA foreign_key_check;";
            await using var reader = await checkCmd.ExecuteReaderAsync(AbortToken);
            (await reader.ReadAsync(AbortToken)).Should().BeFalse();
        }

        // AUTOINCREMENT sequences keep counting across resets.
        await _ExecuteAsync(connection, "INSERT INTO \"orders\" (name) VALUES ('c');");
        (await _ScalarLongAsync(connection, "SELECT id FROM \"orders\";")).Should().Be(3);
    }

    [Fact]
    public async Task should_preserve_foreign_keys_off_when_caller_connection_had_it_disabled()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(
            connection,
            """
            PRAGMA foreign_keys = OFF;
            CREATE TABLE "items" (id INTEGER PRIMARY KEY);
            INSERT INTO "items" VALUES (1);
            """
        );

        var reset = await DatabaseReset.CreateAsync(connection, cancellationToken: AbortToken);
        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "items")).Should().Be(0);
        (await _ScalarLongAsync(connection, "PRAGMA foreign_keys;")).Should().Be(0);
    }

    [Fact]
    public async Task should_support_logical_prefix_isolation_via_table_filter()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE "t_alpha_orders" (id INTEGER PRIMARY KEY);
            CREATE TABLE "t_beta_orders" (id INTEGER PRIMARY KEY);
            INSERT INTO "t_alpha_orders" VALUES (1);
            INSERT INTO "t_beta_orders" VALUES (1);
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions
            {
                TableFilter = static t => t.Name.StartsWith("t_alpha_", StringComparison.OrdinalIgnoreCase),
            },
            AbortToken
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "t_alpha_orders")).Should().Be(0);
        (await _CountAsync(connection, "t_beta_orders")).Should().Be(1);
    }

    [Fact]
    public async Task should_reset_fts5_virtual_tables_and_user_tables_named_like_sqlite_without_corrupting_shadows()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(
            connection,
            """
            CREATE VIRTUAL TABLE "docs" USING fts5(title, body);
            CREATE TABLE "sqlite1x" (id INTEGER PRIMARY KEY);
            CREATE TABLE "docs_archive" (id INTEGER PRIMARY KEY);
            INSERT INTO "docs" (title, body) VALUES ('hello', 'world');
            INSERT INTO "sqlite1x" VALUES (1);
            INSERT INTO "docs_archive" VALUES (1);
            """
        );

        var reset = await DatabaseReset.CreateAsync(connection, cancellationToken: AbortToken);

        reset.TablesToReset.Select(static t => t.Name).Should().Equal(["docs", "docs_archive", "sqlite1x"]);

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "docs")).Should().Be(0);
        (await _CountAsync(connection, "docs_archive")).Should().Be(0);
        (await _CountAsync(connection, "sqlite1x")).Should().Be(0);

        // Verify FTS5 index still works cleanly after reset.
        await _ExecuteAsync(connection, "INSERT INTO \"docs\" (title, body) VALUES ('after', 'reset');");
        (await _ScalarLongAsync(connection, "SELECT COUNT(*) FROM \"docs\" WHERE \"docs\" MATCH 'after';"))
            .Should()
            .Be(1);
    }

    [Fact]
    public async Task should_preserve_prefixed_schema_history_and_host_state_tables_from_services()
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = $"headless-db-reset-{Guid.NewGuid():N}",
            Mode = SqliteOpenMode.Memory,
            Cache = SqliteCacheMode.Shared,
        }.ToString();

        var dialect = SqliteSchemaDialect.Instance;
        var historyTable = dialect.HistoryTableName("app");

        await using var connection = new SqliteConnection(cs);
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(connection, dialect.HistoryTableSql("app"));
        await _ExecuteAsync(
            connection,
            $"""
            INSERT INTO "{historyTable}" (feature, step_version, description, checksum) VALUES ('Features', '1', 'd', 'c');
            CREATE TABLE "app_definitions" (id INTEGER PRIMARY KEY);
            INSERT INTO "app_definitions" VALUES (1);
            CREATE TABLE "app_orders" (id INTEGER PRIMARY KEY);
            INSERT INTO "app_orders" VALUES (1);
            """
        );

        await using var services = new ServiceCollection()
            .AddSingleton(
                new SchemaContribution(
                    feature: "Features",
                    dialect: dialect,
                    createConnection: () => new SqliteConnection(cs),
                    schema: "app",
                    steps: [new SchemaStep("1", "desc", "SELECT 1;")],
                    hostStateTables: ["app_definitions"]
                )
            )
            .BuildServiceProvider();

        var reset = await DatabaseReset.CreateAsync(connection, services, cancellationToken: AbortToken);
        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, historyTable)).Should().Be(1);
        (await _CountAsync(connection, "app_definitions")).Should().Be(1);
        (await _CountAsync(connection, "app_orders")).Should().Be(0);
    }

    [Fact]
    public async Task should_be_a_no_op_when_all_tables_are_preserved_or_empty()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        await _ExecuteAsync(
            connection,
            "CREATE TABLE \"__EFMigrationsHistory\" (id INTEGER PRIMARY KEY); INSERT INTO \"__EFMigrationsHistory\" VALUES (1);"
        );

        var reset = await DatabaseReset.CreateAsync(connection, cancellationToken: AbortToken);
        reset.TablesToReset.Should().BeEmpty();

        await reset.ResetAsync(connection, AbortToken);
        (await _CountAsync(connection, "__EFMigrationsHistory")).Should().Be(1);
    }

    private static async Task _ExecuteAsync(DbConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(AbortToken);
    }

    private static async Task<long> _CountAsync(DbConnection connection, string table)
    {
        return await _ScalarLongAsync(connection, $"SELECT COUNT(*) FROM \"{table}\";");
    }

    private static async Task<long> _ScalarLongAsync(DbConnection connection, string sql)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }
}
