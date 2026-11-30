// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.AspNetCore;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Npgsql;
using Respawn;
using Respawn.Graph;

namespace Tests;

[UsedImplicitly]
[CollectionDefinition(DisableParallelization = true)]
public sealed class ResetPostgreSqlFixture : HeadlessPostgreSqlFixture, ICollectionFixture<ResetPostgreSqlFixture>;

/// <summary>
/// Runs the same reset scenarios under <see cref="DbAdapter.Postgres"/> and
/// <see cref="HeadlessDbAdapter.PostgresDirtyTables"/>, so every guarantee the default reset gives is proven for both.
/// A table's <c>pg_relation_filenode</c> changes on every truncate, which shows whether a reset touched it.
/// </summary>
[Collection<ResetPostgreSqlFixture>]
public sealed class DirtyTablesResetTests(ResetPostgreSqlFixture fixture) : TestBase
{
    public static TheoryData<string> Adapters =>
        [nameof(DbAdapter.Postgres), nameof(HeadlessDbAdapter.PostgresDirtyTables)];

    private const string _Schema = """
        DROP SCHEMA IF EXISTS app CASCADE;
        CREATE SCHEMA app;
        CREATE TABLE app.orders (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, name text NOT NULL);
        CREATE TABLE app.order_lines (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            order_id bigint NOT NULL REFERENCES app.orders (id)
        );
        CREATE TABLE app.untouched (id int PRIMARY KEY);
        CREATE TABLE app.countries (code text PRIMARY KEY);
        CREATE TABLE app.left_side (id int PRIMARY KEY, right_id int);
        CREATE TABLE app.right_side (id int PRIMARY KEY, left_id int REFERENCES app.left_side (id));
        ALTER TABLE app.left_side ADD FOREIGN KEY (right_id) REFERENCES app.right_side (id);
        INSERT INTO app.countries VALUES ('EG'), ('SA');
        """;

    private static readonly Table _Countries = new("app", "countries");

    [Theory]
    [MemberData(nameof(Adapters))]
    public async Task should_empty_every_table_a_test_wrote(string adapter)
    {
        // given
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _Schema);
        var reset = await _CreateResetAsync(connection, adapter);
        await _ExecuteAsync(
            connection,
            """
            INSERT INTO app.orders (name) VALUES ('a'), ('b');
            INSERT INTO app.order_lines (order_id) SELECT id FROM app.orders;
            INSERT INTO app.left_side VALUES (1, NULL);
            INSERT INTO app.right_side VALUES (1, 1);
            UPDATE app.left_side SET right_id = 1;
            """
        );

        // when
        await reset.ResetAsync(connection, AbortToken);

        // then
        foreach (var table in new[] { "orders", "order_lines", "left_side", "right_side" })
        {
            (await _CountAsync(connection, "app." + table)).Should().Be(0, $"app.{table} was written before the reset");
        }
    }

    [Theory]
    [MemberData(nameof(Adapters))]
    public async Task should_keep_preserved_tables_and_the_migrations_history(string adapter)
    {
        // given
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            _Schema
                + """
                CREATE TABLE IF NOT EXISTS public."__EFMigrationsHistory" ("MigrationId" text PRIMARY KEY, "ProductVersion" text NOT NULL);
                TRUNCATE public."__EFMigrationsHistory";
                INSERT INTO public."__EFMigrationsHistory" VALUES ('20260101000000_Initial', '10.0.0');
                INSERT INTO app.orders (name) VALUES ('a');
                """
        );
        var reset = await _CreateResetAsync(connection, adapter, _Countries);

        // when
        await reset.ResetAsync(connection, AbortToken);

        // then
        (await _CountAsync(connection, "app.countries"))
            .Should()
            .Be(2);
        (await _CountAsync(connection, "public.\"__EFMigrationsHistory\"")).Should().Be(1);
        (await _CountAsync(connection, "app.orders")).Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Adapters))]
    public async Task should_keep_identity_sequences_counting_across_a_reset(string adapter)
    {
        // given
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _Schema + "INSERT INTO app.orders (name) VALUES ('a'), ('b');");
        var reset = await _CreateResetAsync(connection, adapter);

        // when
        await reset.ResetAsync(connection, AbortToken);
        await _ExecuteAsync(connection, "INSERT INTO app.orders (name) VALUES ('c');");

        // then
        (await _ScalarAsync(connection, "SELECT id FROM app.orders;"))
            .Should()
            .Be(3L);
    }

    [Theory]
    [MemberData(nameof(Adapters))]
    public async Task should_wait_for_an_open_transaction_on_a_table_no_test_wrote(string adapter)
    {
        // given
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _Schema + "INSERT INTO app.orders (name) VALUES ('a');");
        var reset = await _CreateResetAsync(connection, adapter);

        await using var reader = await _OpenAsync();
        await using var transaction = await reader.BeginTransactionAsync(AbortToken);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM app.untouched;", reader, transaction))
        {
            await read.ExecuteScalarAsync(AbortToken);
        }

        // A lock wait fails at once instead of blocking, which shows the reset asked for the reader's table.
        await _ExecuteAsync(connection, "SET lock_timeout = '50ms';");

        // when
        var act = async () => await reset.ResetAsync(connection, AbortToken);

        // then
        (await act.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.LockNotAvailable);
        await transaction.RollbackAsync(AbortToken);
        (await _CountAsync(connection, "app.orders"))
            .Should()
            .Be(1, "a reset that could not take every lock changes nothing");
    }

    [Fact]
    public async Task should_truncate_only_the_tables_that_hold_rows()
    {
        // given
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _Schema + "INSERT INTO app.orders (name) VALUES ('a');");
        var reset = await _CreateResetAsync(connection, nameof(HeadlessDbAdapter.PostgresDirtyTables), _Countries);
        var before = await _FileNodesAsync(connection);

        // when
        await reset.ResetAsync(connection, AbortToken);

        // then: CASCADE also empties order_lines, whose foreign key references orders, as the default adapter does.
        string[] truncated = ["orders", "order_lines"];
        var after = await _FileNodesAsync(connection);
        after
            .Where(table => truncated.Contains(table.Key))
            .Should()
            .AllSatisfy(table => table.Value.Should().NotBe(before[table.Key]));
        after
            .Where(table => !truncated.Contains(table.Key))
            .Should()
            .BeEquivalentTo(before.Where(table => !truncated.Contains(table.Key)));
    }

    [Fact]
    public async Task should_truncate_every_table_under_the_default_adapter()
    {
        // given
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _Schema + "INSERT INTO app.orders (name) VALUES ('a');");
        var reset = await _CreateResetAsync(connection, nameof(DbAdapter.Postgres), _Countries);
        var before = await _FileNodesAsync(connection);

        // when
        await reset.ResetAsync(connection, AbortToken);

        // then: the baseline the dirty-tables adapter improves on; countries is preserved, the rest are rewritten.
        var after = await _FileNodesAsync(connection);
        after["countries"].Should().Be(before["countries"]);
        after
            .Where(table => !string.Equals(table.Key, "countries", StringComparison.Ordinal))
            .Should()
            .AllSatisfy(table => table.Value.Should().NotBe(before[table.Key]));
    }

    [Fact]
    public async Task should_touch_no_table_when_none_holds_rows()
    {
        // given
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _Schema);
        var reset = await _CreateResetAsync(connection, nameof(HeadlessDbAdapter.PostgresDirtyTables), _Countries);
        var before = await _FileNodesAsync(connection);

        // when
        await reset.ResetAsync(connection, AbortToken);

        // then
        (await _FileNodesAsync(connection))
            .Should()
            .BeEquivalentTo(before);
    }

    [Fact]
    public async Task should_fail_instead_of_skipping_a_table_a_row_security_policy_hides()
    {
        // given: roles are server-wide, so the name is unique to this run and dropped afterwards.
        var role = "reset_tester_" + Guid.NewGuid().ToString("N")[..12];
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            _Schema
                + $"""
                CREATE ROLE {role};
                GRANT USAGE ON SCHEMA app TO {role};
                GRANT ALL ON ALL TABLES IN SCHEMA app TO {role};
                ALTER TABLE app.orders ENABLE ROW LEVEL SECURITY;
                CREATE POLICY hide_all ON app.orders USING (false);
                INSERT INTO app.orders (name) VALUES ('hidden');
                """
        );

        try
        {
            var reset = await _CreateResetAsync(connection, nameof(HeadlessDbAdapter.PostgresDirtyTables));
            await _ExecuteAsync(connection, $"SET ROLE {role};");

            // when
            var act = async () => await reset.ResetAsync(connection, AbortToken);

            // then
            (await act.Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should()
                .Be(PostgresErrorCodes.InsufficientPrivilege);
            await _ExecuteAsync(connection, "RESET ROLE;");
            (await _CountAsync(connection, "app.orders")).Should().Be(1);
        }
        finally
        {
            await _ExecuteAsync(
                connection,
                $"RESET ROLE; DROP SCHEMA app CASCADE; DROP OWNED BY {role}; DROP ROLE {role};"
            );
        }
    }

    private async Task<NpgsqlConnection> _OpenAsync()
    {
        // Unpooled, so a session setting a test changes (lock_timeout, role) never reaches another test.
        var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Pooling = false }.ToString()
        );
        await connection.OpenAsync(AbortToken);
        return connection;
    }

    private static Task<DatabaseReset> _CreateResetAsync(
        NpgsqlConnection connection,
        string adapter,
        params Table[] preserve
    )
    {
        return DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions
            {
                DbAdapter = string.Equals(adapter, nameof(DbAdapter.Postgres), StringComparison.Ordinal)
                    ? DbAdapter.Postgres
                    : HeadlessDbAdapter.PostgresDirtyTables,
                TablesToPreserve = [.. preserve],
            },
            AbortToken
        );
    }

    private static async Task<Dictionary<string, long>> _FileNodesAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand(
            "SELECT c.relname, pg_relation_filenode(c.oid)::bigint FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'app' AND c.relkind = 'r';",
            connection
        );
        await using var reader = await command.ExecuteReaderAsync(AbortToken);
        var nodes = new Dictionary<string, long>(StringComparer.Ordinal);

        while (await reader.ReadAsync(AbortToken))
        {
            nodes[reader.GetString(0)] = reader.GetInt64(1);
        }

        return nodes;
    }

    private static async Task<long> _CountAsync(NpgsqlConnection connection, string table)
    {
        return (long)(await _ScalarAsync(connection, $"SELECT count(*) FROM {table};"))!;
    }

    private static async Task<object?> _ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(AbortToken);
    }

    private static async Task _ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(AbortToken);
    }
}
