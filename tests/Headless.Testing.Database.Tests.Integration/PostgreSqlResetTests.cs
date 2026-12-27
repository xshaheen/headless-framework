// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Testing.Database;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class ResetPostgreSqlFixture : HeadlessPostgreSqlFixture, ICollectionFixture<ResetPostgreSqlFixture>;

[Collection<ResetPostgreSqlFixture>]
public sealed class PostgreSqlResetTests(ResetPostgreSqlFixture fixture) : TestBase
{
    public static TheoryData<PostgreSqlResetStrategy> CycleCapableStrategies =>
        [PostgreSqlResetStrategy.ReplicaDelete, PostgreSqlResetStrategy.DirtyTruncate];

    public static TheoryData<PostgreSqlResetStrategy> AllStrategies =>
        [
            PostgreSqlResetStrategy.ReplicaDelete,
            PostgreSqlResetStrategy.DirtyTruncate,
            PostgreSqlResetStrategy.OrderedDelete,
        ];

    private const string _SchemaWithCycles = """
        DROP SCHEMA IF EXISTS app CASCADE;
        CREATE SCHEMA app;
        CREATE TABLE app.orders (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, name text NOT NULL);
        CREATE TABLE app.order_lines (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            order_id bigint NOT NULL REFERENCES app.orders (id)
        );
        CREATE TABLE app.categories (
            id int PRIMARY KEY,
            parent_id int REFERENCES app.categories (id)
        );
        CREATE TABLE app.untouched (id int PRIMARY KEY);
        CREATE TABLE app.countries (code text PRIMARY KEY);
        CREATE TABLE app.left_side (id int PRIMARY KEY, right_id int);
        CREATE TABLE app.right_side (id int PRIMARY KEY, left_id int REFERENCES app.left_side (id));
        ALTER TABLE app.left_side ADD FOREIGN KEY (right_id) REFERENCES app.right_side (id);
        INSERT INTO app.countries VALUES ('EG'), ('SA');
        """;

    private const string _AcyclicSchema = """
        DROP SCHEMA IF EXISTS app CASCADE;
        CREATE SCHEMA app;
        CREATE TABLE app.orders (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, name text NOT NULL);
        CREATE TABLE app.order_lines (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            order_id bigint NOT NULL REFERENCES app.orders (id)
        );
        CREATE TABLE app.categories (
            id int PRIMARY KEY,
            parent_id int REFERENCES app.categories (id)
        );
        CREATE TABLE app.untouched (id int PRIMARY KEY);
        CREATE TABLE app.countries (code text PRIMARY KEY);
        INSERT INTO app.countries VALUES ('EG'), ('SA');
        """;

    private static readonly DatabaseTable _Countries = new("app", "countries");

    [Theory]
    [MemberData(nameof(CycleCapableStrategies))]
    public async Task should_empty_every_table_including_self_references_and_fk_cycles(PostgreSqlResetStrategy strategy)
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _SchemaWithCycles);
        var reset = await _CreateResetAsync(connection, strategy, _Countries);
        reset.Engine.Should().Be(DatabaseResetEngine.PostgreSql);

        await _ExecuteAsync(
            connection,
            """
            INSERT INTO app.orders (name) VALUES ('a'), ('b');
            INSERT INTO app.order_lines (order_id) SELECT id FROM app.orders;
            INSERT INTO app.categories VALUES (1, NULL), (2, 1);
            INSERT INTO app.left_side VALUES (1, NULL);
            INSERT INTO app.right_side VALUES (1, 1);
            UPDATE app.left_side SET right_id = 1;
            """
        );

        await reset.ResetAsync(connection, AbortToken);

        foreach (var table in new[] { "orders", "order_lines", "categories", "left_side", "right_side" })
        {
            (await _CountAsync(connection, "app." + table)).Should().Be(0, $"app.{table} was written before reset");
        }

        (await _CountAsync(connection, "app.countries")).Should().Be(2);
    }

    [Theory]
    [MemberData(nameof(AllStrategies))]
    public async Task should_keep_preserved_tables_history_tables_and_identity_sequences(
        PostgreSqlResetStrategy strategy
    )
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            _AcyclicSchema
                + """
                CREATE TABLE IF NOT EXISTS public."__EFMigrationsHistory" ("MigrationId" text PRIMARY KEY, "ProductVersion" text NOT NULL);
                CREATE TABLE IF NOT EXISTS app.headless_schema_history (feature text PRIMARY KEY);
                TRUNCATE public."__EFMigrationsHistory";
                INSERT INTO public."__EFMigrationsHistory" VALUES ('20260101000000_Initial', '10.0.0');
                INSERT INTO app.headless_schema_history VALUES ('Features');
                INSERT INTO app.orders (name) VALUES ('a'), ('b');
                INSERT INTO app.order_lines (order_id) SELECT id FROM app.orders;
                INSERT INTO app.categories VALUES (1, NULL), (2, 1);
                """
        );
        var reset = await _CreateResetAsync(connection, strategy, _Countries);

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "app.countries")).Should().Be(2);
        (await _CountAsync(connection, "public.\"__EFMigrationsHistory\"")).Should().Be(1);
        (await _CountAsync(connection, "app.headless_schema_history")).Should().Be(1);
        (await _CountAsync(connection, "app.orders")).Should().Be(0);
        (await _CountAsync(connection, "app.order_lines")).Should().Be(0);
        (await _CountAsync(connection, "app.categories")).Should().Be(0);

        await _ExecuteAsync(connection, "INSERT INTO app.orders (name) VALUES ('c');");
        (await _ScalarAsync(connection, "SELECT id FROM app.orders;")).Should().Be(3L);
    }

    [Fact]
    public async Task should_throw_on_create_when_ordered_delete_encounters_a_foreign_key_cycle()
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _SchemaWithCycles);

        var act = async () => await _CreateResetAsync(connection, PostgreSqlResetStrategy.OrderedDelete, _Countries);

        await act.Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("*foreign-key cycle*left_side*right_side*");
    }

    [Fact]
    public async Task should_allow_non_superuser_ordered_delete_without_blocking_readers()
    {
        var role = "reset_ordered_" + Guid.NewGuid().ToString("N")[..12];
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            _AcyclicSchema
                + $"""
                CREATE ROLE {role};
                GRANT USAGE ON SCHEMA app TO {role};
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA app TO {role};
                GRANT USAGE ON ALL SEQUENCES IN SCHEMA app TO {role};
                """
        );

        try
        {
            await _ExecuteAsync(connection, $"SET ROLE {role};");
            var reset = await _CreateResetAsync(connection, PostgreSqlResetStrategy.OrderedDelete, _Countries);
            await _ExecuteAsync(
                connection,
                """
                INSERT INTO app.orders (name) VALUES ('a');
                INSERT INTO app.order_lines (order_id) SELECT id FROM app.orders;
                """
            );

            await using var reader = await _OpenAsync();
            await using var readerTx = await reader.BeginTransactionAsync(AbortToken);
            await using (var read = new NpgsqlCommand("SELECT count(*) FROM app.untouched;", reader, readerTx))
            {
                await read.ExecuteScalarAsync(AbortToken);
            }

            await _ExecuteAsync(connection, "SET lock_timeout = '50ms';");
            await reset.ResetAsync(connection, AbortToken);

            (await _CountAsync(connection, "app.orders")).Should().Be(0);
            (await _CountAsync(connection, "app.order_lines")).Should().Be(0);
            (await _CountAsync(connection, "app.countries")).Should().Be(2);
            await readerTx.RollbackAsync(AbortToken);
        }
        finally
        {
            await _ExecuteAsync(
                connection,
                $"RESET ROLE; DROP SCHEMA app CASCADE; DROP OWNED BY {role}; DROP ROLE {role};"
            );
        }
    }

    [Fact]
    public async Task should_wait_for_open_transaction_and_truncate_only_dirty_tables_under_dirty_truncate()
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _SchemaWithCycles + "INSERT INTO app.orders (name) VALUES ('a');");
        var reset = await _CreateResetAsync(connection, PostgreSqlResetStrategy.DirtyTruncate, _Countries);

        await using var reader = await _OpenAsync();
        await using var transaction = await reader.BeginTransactionAsync(AbortToken);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM app.untouched;", reader, transaction))
        {
            await read.ExecuteScalarAsync(AbortToken);
        }

        await _ExecuteAsync(connection, "SET lock_timeout = '50ms';");

        var blocked = async () => await reset.ResetAsync(connection, AbortToken);
        (await blocked.Should().ThrowAsync<PostgresException>())
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.LockNotAvailable);

        await transaction.RollbackAsync(AbortToken);
        await _ExecuteAsync(connection, "SET lock_timeout = '0';");

        var before = await _FileNodesAsync(connection);
        await reset.ResetAsync(connection, AbortToken);
        var after = await _FileNodesAsync(connection);

        string[] truncated = ["orders", "order_lines"];
        after.Where(t => truncated.Contains(t.Key)).Should().AllSatisfy(t => t.Value.Should().NotBe(before[t.Key]));
        after
            .Where(t => !truncated.Contains(t.Key))
            .Should()
            .BeEquivalentTo(before.Where(t => !truncated.Contains(t.Key)));

        // Second reset with zero dirty tables touches no table at all.
        await reset.ResetAsync(connection, AbortToken);
        (await _FileNodesAsync(connection)).Should().BeEquivalentTo(after);
    }

    [Theory]
    [MemberData(nameof(AllStrategies))]
    public async Task should_fail_loudly_instead_of_skipping_a_table_hidden_by_row_security(
        PostgreSqlResetStrategy strategy
    )
    {
        var role = "reset_rls_" + Guid.NewGuid().ToString("N")[..12];
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            _AcyclicSchema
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
            var reset = await _CreateResetAsync(connection, strategy, _Countries);
            await _ExecuteAsync(connection, $"SET ROLE {role};");

            var act = async () => await reset.ResetAsync(connection, AbortToken);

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

    [Fact]
    public async Task should_skip_clean_tables_not_block_readers_and_keep_preserved_children_under_replica_delete()
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            _SchemaWithCycles
                + """
                CREATE TABLE app.preserved_audit (id int PRIMARY KEY, order_id bigint REFERENCES app.orders (id));
                CREATE FUNCTION app.forbid_delete_on_untouched() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'clean table must not receive DELETE';
                END;
                $$;
                CREATE TRIGGER forbid_delete BEFORE DELETE ON app.untouched
                    FOR EACH STATEMENT EXECUTE FUNCTION app.forbid_delete_on_untouched();
                ALTER TABLE app.untouched ENABLE ALWAYS TRIGGER forbid_delete;
                """
        );

        var reset = await _CreateResetAsync(
            connection,
            PostgreSqlResetStrategy.ReplicaDelete,
            _Countries,
            new DatabaseTable("app", "preserved_audit")
        );

        await using var reader = await _OpenAsync();
        await using var readerTx = await reader.BeginTransactionAsync(AbortToken);
        await using (var read = new NpgsqlCommand("SELECT count(*) FROM app.untouched;", reader, readerTx))
        {
            await read.ExecuteScalarAsync(AbortToken);
        }

        await _ExecuteAsync(connection, "SET lock_timeout = '50ms';");
        await _ExecuteAsync(connection, "INSERT INTO app.preserved_audit VALUES (1, NULL);");

        for (var cycle = 0; cycle < 2; cycle++)
        {
            await _ExecuteAsync(
                connection,
                """
                INSERT INTO app.orders (name) VALUES ('a');
                INSERT INTO app.order_lines (order_id) SELECT id FROM app.orders;
                INSERT INTO app.left_side VALUES (1, NULL);
                INSERT INTO app.right_side VALUES (1, 1);
                UPDATE app.left_side SET right_id = 1;
                """
            );

            await reset.ResetAsync(connection, AbortToken);

            (await _CountAsync(connection, "app.orders")).Should().Be(0);
            (await _CountAsync(connection, "app.order_lines")).Should().Be(0);
            (await _CountAsync(connection, "app.left_side")).Should().Be(0);
            (await _CountAsync(connection, "app.right_side")).Should().Be(0);
            (await _CountAsync(connection, "app.countries")).Should().Be(2);
            (await _CountAsync(connection, "app.preserved_audit")).Should().Be(1);
        }

        await readerTx.RollbackAsync(AbortToken);
    }

    [Fact]
    public async Task should_reset_declarative_partitioned_tables_without_listing_leaf_partitions()
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            """
            DROP SCHEMA IF EXISTS part_app CASCADE;
            CREATE SCHEMA part_app;
            CREATE TABLE part_app.events (id int NOT NULL, bucket int NOT NULL, PRIMARY KEY (id, bucket)) PARTITION BY RANGE (bucket);
            CREATE TABLE part_app.events_p1 PARTITION OF part_app.events FOR VALUES FROM (0) TO (10);
            CREATE TABLE part_app.events_p2 PARTITION OF part_app.events FOR VALUES FROM (10) TO (20);
            INSERT INTO part_app.events VALUES (1, 5), (2, 15);
            """
        );

        try
        {
            var reset = await DatabaseReset.CreateAsync(
                connection,
                new DatabaseResetOptions { SchemasToInclude = ["part_app"] },
                AbortToken
            );

            reset.TablesToReset.Should().ContainSingle().Which.Should().Be(new DatabaseTable("part_app", "events"));

            await reset.ResetAsync(connection, AbortToken);
            (await _CountAsync(connection, "part_app.events")).Should().Be(0);
        }
        finally
        {
            await _ExecuteAsync(connection, "DROP SCHEMA IF EXISTS part_app CASCADE;");
        }
    }

    [Fact]
    public async Task should_order_deletes_and_detect_cycles_for_foreign_keys_on_declarative_leaf_partitions()
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            """
            DROP SCHEMA IF EXISTS part_fk CASCADE;
            CREATE SCHEMA part_fk;
            CREATE TABLE part_fk.accounts (id int PRIMARY KEY);
            CREATE TABLE part_fk.events (id int NOT NULL, bucket int NOT NULL, account_id int NOT NULL, PRIMARY KEY (id, bucket)) PARTITION BY RANGE (bucket);
            CREATE TABLE part_fk.events_p1 PARTITION OF part_fk.events FOR VALUES FROM (0) TO (10);
            ALTER TABLE part_fk.events_p1 ADD FOREIGN KEY (account_id) REFERENCES part_fk.accounts (id);
            INSERT INTO part_fk.accounts VALUES (1);
            INSERT INTO part_fk.events VALUES (10, 5, 1);
            """
        );

        try
        {
            var reset = await DatabaseReset.CreateAsync(
                connection,
                new DatabaseResetOptions
                {
                    PostgreSqlStrategy = PostgreSqlResetStrategy.OrderedDelete,
                    SchemasToInclude = ["part_fk"],
                    MaxAttempts = 1,
                },
                AbortToken
            );

            await reset.ResetAsync(connection, AbortToken);
            (await _CountAsync(connection, "part_fk.events")).Should().Be(0);
            (await _CountAsync(connection, "part_fk.accounts")).Should().Be(0);

            // Adding a reverse FK into the partitioned table creates a cycle through the leaf partition.
            await _ExecuteAsync(
                connection,
                """
                ALTER TABLE part_fk.accounts ADD COLUMN last_event_id int;
                ALTER TABLE part_fk.accounts ADD COLUMN last_event_bucket int;
                ALTER TABLE part_fk.accounts ADD FOREIGN KEY (last_event_id, last_event_bucket) REFERENCES part_fk.events (id, bucket);
                """
            );

            var cycleAct = async () =>
                await DatabaseReset.CreateAsync(
                    connection,
                    new DatabaseResetOptions
                    {
                        PostgreSqlStrategy = PostgreSqlResetStrategy.OrderedDelete,
                        SchemasToInclude = ["part_fk"],
                        MaxAttempts = 1,
                    },
                    AbortToken
                );

            await cycleAct
                .Should()
                .ThrowExactlyAsync<InvalidOperationException>()
                .WithMessage("*foreign-key cycle*accounts*events*");
        }
        finally
        {
            await _ExecuteAsync(connection, "DROP SCHEMA IF EXISTS part_fk CASCADE;");
        }
    }

    [Fact]
    public async Task should_order_deletes_and_detect_cycles_across_cascading_preserved_tables_under_ordered_delete()
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            """
            DROP SCHEMA IF EXISTS cascade_p CASCADE;
            CREATE SCHEMA cascade_p;
            CREATE TABLE cascade_p.alpha_parent (id int PRIMARY KEY);
            CREATE TABLE cascade_p.mid_preserved (
                id int PRIMARY KEY,
                parent_id int NOT NULL REFERENCES cascade_p.alpha_parent (id) ON DELETE CASCADE
            );
            CREATE TABLE cascade_p.zebra_child (
                id int PRIMARY KEY,
                mid_id int NOT NULL REFERENCES cascade_p.mid_preserved (id) ON DELETE NO ACTION
            );
            INSERT INTO cascade_p.alpha_parent VALUES (1);
            INSERT INTO cascade_p.mid_preserved VALUES (10, 1);
            INSERT INTO cascade_p.zebra_child VALUES (100, 10);
            """
        );

        try
        {
            var reset = await DatabaseReset.CreateAsync(
                connection,
                new DatabaseResetOptions
                {
                    PostgreSqlStrategy = PostgreSqlResetStrategy.OrderedDelete,
                    SchemasToInclude = ["cascade_p"],
                    TablesToPreserve = [new DatabaseTable("cascade_p", "mid_preserved")],
                    MaxAttempts = 1,
                },
                AbortToken
            );

            await reset.ResetAsync(connection, AbortToken);
            (await _CountAsync(connection, "cascade_p.zebra_child")).Should().Be(0);
            (await _CountAsync(connection, "cascade_p.alpha_parent")).Should().Be(0);
            (await _CountAsync(connection, "cascade_p.mid_preserved")).Should().Be(0);

            await _ExecuteAsync(
                connection,
                """
                ALTER TABLE cascade_p.alpha_parent ADD COLUMN zebra_id int REFERENCES cascade_p.zebra_child (id);
                """
            );

            var cycleAct = async () =>
                await DatabaseReset.CreateAsync(
                    connection,
                    new DatabaseResetOptions
                    {
                        PostgreSqlStrategy = PostgreSqlResetStrategy.OrderedDelete,
                        SchemasToInclude = ["cascade_p"],
                        TablesToPreserve = [new DatabaseTable("cascade_p", "mid_preserved")],
                        MaxAttempts = 1,
                    },
                    AbortToken
                );

            await cycleAct
                .Should()
                .ThrowExactlyAsync<InvalidOperationException>()
                .WithMessage("*foreign-key cycle*alpha_parent*zebra_child*");
        }
        finally
        {
            await _ExecuteAsync(connection, "DROP SCHEMA IF EXISTS cascade_p CASCADE;");
        }
    }

    [Fact]
    public async Task should_support_logical_schema_and_prefix_isolation_in_a_shared_database()
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(
            connection,
            """
            DROP SCHEMA IF EXISTS iso_a CASCADE;
            DROP SCHEMA IF EXISTS iso_b CASCADE;
            CREATE SCHEMA iso_a;
            CREATE SCHEMA iso_b;
            CREATE TABLE iso_a.t_one_orders (id int PRIMARY KEY);
            CREATE TABLE iso_a.t_two_orders (id int PRIMARY KEY);
            CREATE TABLE iso_b.orders (id int PRIMARY KEY);
            INSERT INTO iso_a.t_one_orders VALUES (1);
            INSERT INTO iso_a.t_two_orders VALUES (1);
            INSERT INTO iso_b.orders VALUES (1);
            """
        );

        try
        {
            var reset = await DatabaseReset.CreateAsync(
                connection,
                new DatabaseResetOptions
                {
                    SchemasToInclude = ["iso_a"],
                    TableFilter = static t => t.Name.StartsWith("t_one_", StringComparison.Ordinal),
                },
                AbortToken
            );

            await reset.ResetAsync(connection, AbortToken);

            (await _CountAsync(connection, "iso_a.t_one_orders")).Should().Be(0);
            (await _CountAsync(connection, "iso_a.t_two_orders")).Should().Be(1);
            (await _CountAsync(connection, "iso_b.orders")).Should().Be(1);
        }
        finally
        {
            await _ExecuteAsync(connection, "DROP SCHEMA IF EXISTS iso_a, iso_b CASCADE;");
        }
    }

    [Fact]
    public async Task should_honor_native_cancellation_token_without_closing_connection()
    {
        await using var connection = await _OpenAsync();
        await _ExecuteAsync(connection, _AcyclicSchema + "INSERT INTO app.orders (name) VALUES ('a');");
        var reset = await _CreateResetAsync(connection, PostgreSqlResetStrategy.DirtyTruncate, _Countries);

        await using var holder = await _OpenAsync();
        await using var holderTx = await holder.BeginTransactionAsync(AbortToken);
        await using (
            var lockCmd = new NpgsqlCommand("LOCK TABLE app.orders IN ACCESS EXCLUSIVE MODE;", holder, holderTx)
        )
        {
            await lockCmd.ExecuteNonQueryAsync(AbortToken);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));

        var act = async () => await reset.ResetAsync(connection, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        await holderTx.RollbackAsync(AbortToken);

        // Native command cancellation leaves the connection open and immediately usable for the next reset.
        connection.State.Should().Be(ConnectionState.Open);
        await reset.ResetAsync(connection, AbortToken);
        (await _CountAsync(connection, "app.orders")).Should().Be(0);
    }

    private async Task<NpgsqlConnection> _OpenAsync()
    {
        var connection = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Pooling = false }.ToString()
        );
        await connection.OpenAsync(AbortToken);
        return connection;
    }

    private static Task<DatabaseReset> _CreateResetAsync(
        NpgsqlConnection connection,
        PostgreSqlResetStrategy strategy,
        params DatabaseTable[] preserve
    )
    {
        return DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions
            {
                PostgreSqlStrategy = strategy,
                TablesToPreserve = [.. preserve],
                MaxAttempts = 1,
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
