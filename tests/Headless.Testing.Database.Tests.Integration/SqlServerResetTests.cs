// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Testing.Database;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class ResetSqlServerFixture : HeadlessSqlServerFixture, ICollectionFixture<ResetSqlServerFixture>;

[Collection<ResetSqlServerFixture>]
public sealed class SqlServerResetTests(ResetSqlServerFixture fixture) : TestBase
{
    [Fact]
    public async Task should_reset_fk_chains_self_references_and_cycles_while_keeping_constraints_trusted()
    {
        var db = fixture.DerivedDatabaseName("fk_cycles");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(
            connection,
            """
            CREATE SCHEMA [app];
            """
        );
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [dbo].[__EFMigrationsHistory] ([MigrationId] nvarchar(150) PRIMARY KEY, [ProductVersion] nvarchar(32) NOT NULL);
            CREATE TABLE [app].[headless_schema_history] ([Feature] nvarchar(100) PRIMARY KEY);
            CREATE TABLE [app].[countries] ([code] nvarchar(10) PRIMARY KEY);
            CREATE TABLE [app].[orders] ([id] bigint IDENTITY(1,1) PRIMARY KEY, [name] nvarchar(100) NOT NULL);
            CREATE TABLE [app].[order_lines] ([id] bigint IDENTITY(1,1) PRIMARY KEY, [order_id] bigint NOT NULL REFERENCES [app].[orders]([id]));
            CREATE TABLE [app].[categories] ([id] int PRIMARY KEY, [parent_id] int NULL REFERENCES [app].[categories]([id]));
            CREATE TABLE [app].[cycle_parent] ([id] int PRIMARY KEY);
            CREATE TABLE [app].[left_side] ([id] int PRIMARY KEY, [right_id] int NULL, [parent_id] int NULL REFERENCES [app].[cycle_parent]([id]));
            CREATE TABLE [app].[right_side] ([id] int PRIMARY KEY, [left_id] int NULL REFERENCES [app].[left_side]([id]));
            ALTER TABLE [app].[left_side] ADD CONSTRAINT [FK_left_right] FOREIGN KEY ([right_id]) REFERENCES [app].[right_side]([id]);
            CREATE TABLE [app].[cycle_child] ([id] int PRIMARY KEY, [left_id] int NOT NULL REFERENCES [app].[left_side]([id]));
            CREATE TABLE [app].[untouched] ([id] int PRIMARY KEY);

            INSERT INTO [dbo].[__EFMigrationsHistory] VALUES (N'20260101_Init', N'10.0.0');
            INSERT INTO [app].[headless_schema_history] VALUES (N'Features');
            INSERT INTO [app].[countries] VALUES (N'EG'), (N'SA');
            """
        );
        await _ExecuteAsync(
            connection,
            """
            CREATE TRIGGER [app].[tr_forbid_delete_untouched]
            ON [app].[untouched]
            AFTER DELETE
            AS
            BEGIN
                THROW 50001, 'Clean table must not receive DELETE', 1;
            END;
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions { TablesToPreserve = [new DatabaseTable("app", "countries")], MaxAttempts = 1 },
            AbortToken
        );

        reset.Engine.Should().Be(DatabaseResetEngine.SqlServer);

        await _ExecuteAsync(
            connection,
            """
            INSERT INTO [app].[orders] ([name]) VALUES (N'a'), (N'b');
            INSERT INTO [app].[order_lines] ([order_id]) SELECT [id] FROM [app].[orders];
            INSERT INTO [app].[categories] VALUES (1, NULL), (2, 1);
            INSERT INTO [app].[cycle_parent] VALUES (10);
            INSERT INTO [app].[left_side] VALUES (1, NULL, 10);
            INSERT INTO [app].[right_side] VALUES (1, 1);
            UPDATE [app].[left_side] SET [right_id] = 1;
            INSERT INTO [app].[cycle_child] VALUES (100, 1);
            """
        );

        await reset.ResetAsync(connection, AbortToken);

        foreach (
            var table in new[]
            {
                "orders",
                "order_lines",
                "categories",
                "cycle_parent",
                "left_side",
                "right_side",
                "cycle_child",
            }
        )
        {
            (await _CountAsync(connection, $"[app].[{table}]")).Should().Be(0, $"[app].[{table}] should be cleared");
        }

        (await _CountAsync(connection, "[app].[countries]")).Should().Be(2);
        (await _CountAsync(connection, "[dbo].[__EFMigrationsHistory]")).Should().Be(1);
        (await _CountAsync(connection, "[app].[headless_schema_history]")).Should().Be(1);

        // Every foreign key must stay trusted after cycle reset (WITH CHECK CHECK CONSTRAINT ALL).
        var untrustedCount = Convert.ToInt32(
            await _ScalarAsync(connection, "SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1;"),
            CultureInfo.InvariantCulture
        );
        untrustedCount.Should().Be(0);

        // IDENTITY keeps counting across resets.
        await _ExecuteAsync(connection, "INSERT INTO [app].[orders] ([name]) VALUES (N'c');");
        Convert
            .ToInt64(await _ScalarAsync(connection, "SELECT [id] FROM [app].[orders];"), CultureInfo.InvariantCulture)
            .Should()
            .Be(3L);
    }

    [Fact]
    public async Task should_auto_detect_and_reset_temporal_tables_and_history_while_keeping_versioning_enabled()
    {
        var db = fixture.DerivedDatabaseName("temporal");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(connection, "CREATE SCHEMA [app];");
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [app].[audited_items] (
                [id] int PRIMARY KEY,
                [name] nvarchar(100) NOT NULL,
                [valid_from] datetime2 GENERATED ALWAYS AS ROW START NOT NULL,
                [valid_to] datetime2 GENERATED ALWAYS AS ROW END NOT NULL,
                PERIOD FOR SYSTEM_TIME ([valid_from], [valid_to])
            ) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [app].[audited_items_history]));

            CREATE TABLE [app].[preserved_temporal] (
                [id] int PRIMARY KEY,
                [name] nvarchar(100) NOT NULL,
                [valid_from] datetime2 GENERATED ALWAYS AS ROW START NOT NULL,
                [valid_to] datetime2 GENERATED ALWAYS AS ROW END NOT NULL,
                PERIOD FOR SYSTEM_TIME ([valid_from], [valid_to])
            ) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [app].[preserved_temporal_history]));

            INSERT INTO [app].[preserved_temporal] ([id], [name]) VALUES (1, N'v1');
            UPDATE [app].[preserved_temporal] SET [name] = N'v2' WHERE [id] = 1;
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions
            {
                TablesToPreserve = [new DatabaseTable("app", "preserved_temporal")],
                MaxAttempts = 1,
            },
            AbortToken
        );

        // Case 1: both main and history hold rows.
        await _ExecuteAsync(
            connection,
            """
            INSERT INTO [app].[audited_items] ([id], [name]) VALUES (1, N'v1');
            UPDATE [app].[audited_items] SET [name] = N'v2' WHERE [id] = 1;
            """
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "[app].[audited_items]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[audited_items_history]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[preserved_temporal]")).Should().Be(1);
        (await _CountAsync(connection, "[app].[preserved_temporal_history]")).Should().Be(1);

        // System versioning must be back ON (temporal_type = 2).
        Convert
            .ToInt32(
                await _ScalarAsync(
                    connection,
                    "SELECT temporal_type FROM sys.tables WHERE object_id = OBJECT_ID(N'[app].[audited_items]');"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .Be(2);

        // Case 2: main table is empty after insert+delete, but history still holds a row.
        await _ExecuteAsync(
            connection,
            """
            INSERT INTO [app].[audited_items] ([id], [name]) VALUES (2, N'ephemeral');
            DELETE FROM [app].[audited_items] WHERE [id] = 2;
            """
        );
        (await _CountAsync(connection, "[app].[audited_items]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[audited_items_history]")).Should().Be(1);

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "[app].[audited_items_history]")).Should().Be(0);
    }

    [Fact]
    public async Task should_support_logical_schema_and_prefix_isolation_on_sql_server()
    {
        var db = fixture.DerivedDatabaseName("logical_iso");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(connection, "CREATE SCHEMA [iso_a];");
        await _ExecuteAsync(connection, "CREATE SCHEMA [iso_b];");
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [iso_a].[t_one_orders] ([id] int PRIMARY KEY);
            CREATE TABLE [iso_a].[t_two_orders] ([id] int PRIMARY KEY);
            CREATE TABLE [iso_b].[orders] ([id] int PRIMARY KEY);
            INSERT INTO [iso_a].[t_one_orders] VALUES (1);
            INSERT INTO [iso_a].[t_two_orders] VALUES (1);
            INSERT INTO [iso_b].[orders] VALUES (1);
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions
            {
                SchemasToInclude = ["iso_a"],
                TableFilter = static t => t.Name.StartsWith("t_one_", StringComparison.OrdinalIgnoreCase),
                MaxAttempts = 1,
            },
            AbortToken
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "[iso_a].[t_one_orders]")).Should().Be(0);
        (await _CountAsync(connection, "[iso_a].[t_two_orders]")).Should().Be(1);
        (await _CountAsync(connection, "[iso_b].[orders]")).Should().Be(1);
    }

    [Fact]
    public async Task should_honor_native_cancellation_token_without_closing_connection()
    {
        var db = fixture.DerivedDatabaseName("cancel");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(
            connection,
            "CREATE TABLE [dbo].[orders] ([id] int PRIMARY KEY); INSERT INTO [dbo].[orders] VALUES (1);"
        );
        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions { MaxAttempts = 1 },
            AbortToken
        );

        await using var holder = await _OpenAsync(db);
        await using var holderTx = await holder.BeginTransactionAsync(AbortToken);
        await using (
            var lockCmd = new SqlCommand(
                "SELECT * FROM [dbo].[orders] WITH (TABLOCKX, HOLDLOCK);",
                holder,
                (SqlTransaction)holderTx
            )
        )
        {
            await lockCmd.ExecuteNonQueryAsync(AbortToken);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(150));

        var act = async () => await reset.ResetAsync(connection, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        await holderTx.RollbackAsync(AbortToken);

        connection.State.Should().Be(ConnectionState.Open);
        await reset.ResetAsync(connection, AbortToken);
        (await _CountAsync(connection, "[dbo].[orders]")).Should().Be(0);
    }

    [Fact]
    public async Task should_restore_system_versioning_when_temporal_table_was_left_disabled_and_empty()
    {
        var db = fixture.DerivedDatabaseName("temporal_rec");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(connection, "CREATE SCHEMA [app];");
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [app].[audited_items] (
                [id] int PRIMARY KEY,
                [name] nvarchar(100) NOT NULL,
                [valid_from] datetime2 GENERATED ALWAYS AS ROW START NOT NULL,
                [valid_to] datetime2 GENERATED ALWAYS AS ROW END NOT NULL,
                PERIOD FOR SYSTEM_TIME ([valid_from], [valid_to])
            ) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [app].[audited_items_history]));
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions { MaxAttempts = 1 },
            AbortToken
        );

        // Simulate a prior attempt that committed DELETEs (leaving both tables empty) and failed before restoring ON.
        await _ExecuteAsync(connection, "ALTER TABLE [app].[audited_items] SET (SYSTEM_VERSIONING = OFF);");

        await reset.ResetAsync(connection, AbortToken);

        Convert
            .ToInt32(
                await _ScalarAsync(
                    connection,
                    "SELECT temporal_type FROM sys.tables WHERE object_id = OBJECT_ID(N'[app].[audited_items]');"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .Be(2);
    }

    [Fact]
    public async Task should_preserve_history_retention_period_when_resetting_temporal_tables()
    {
        var db = fixture.DerivedDatabaseName("temporal_ret");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(connection, "CREATE SCHEMA [app];");
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [app].[retained_items] (
                [id] int PRIMARY KEY,
                [name] nvarchar(100) NOT NULL,
                [valid_from] datetime2 GENERATED ALWAYS AS ROW START NOT NULL,
                [valid_to] datetime2 GENERATED ALWAYS AS ROW END NOT NULL,
                PERIOD FOR SYSTEM_TIME ([valid_from], [valid_to])
            ) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = [app].[retained_items_history], HISTORY_RETENTION_PERIOD = 6 MONTHS));
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions { MaxAttempts = 1 },
            AbortToken
        );

        await _ExecuteAsync(
            connection,
            """
            INSERT INTO [app].[retained_items] ([id], [name]) VALUES (1, N'v1');
            UPDATE [app].[retained_items] SET [name] = N'v2' WHERE [id] = 1;
            """
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "[app].[retained_items]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[retained_items_history]")).Should().Be(0);

        Convert
            .ToInt32(
                await _ScalarAsync(
                    connection,
                    "SELECT history_retention_period FROM sys.tables WHERE object_id = OBJECT_ID(N'[app].[retained_items]');"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .Be(6);
        Convert
            .ToString(
                await _ScalarAsync(
                    connection,
                    "SELECT history_retention_period_unit_desc FROM sys.tables WHERE object_id = OBJECT_ID(N'[app].[retained_items]');"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .Be("MONTH");
    }

    [Fact]
    public async Task should_preserve_disabled_and_untrusted_constraints_during_cycle_reset()
    {
        var db = fixture.DerivedDatabaseName("cycle_flags");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(connection, "CREATE SCHEMA [app];");
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [app].[left_side] (
                [id] int PRIMARY KEY,
                [right_id] int NULL,
                [untrusted_right_id] int NULL,
                [disabled_right_id] int NULL,
                [score] int NOT NULL CONSTRAINT [CK_left_disabled] CHECK ([score] > 0),
                [rating] int NOT NULL CONSTRAINT [CK_left_untrusted] CHECK ([rating] > 0)
            );
            CREATE TABLE [app].[right_side] (
                [id] int PRIMARY KEY,
                [left_id] int NULL CONSTRAINT [FK_right_left_trusted] FOREIGN KEY REFERENCES [app].[left_side]([id])
            );
            ALTER TABLE [app].[left_side] ADD CONSTRAINT [FK_left_right_trusted] FOREIGN KEY ([right_id]) REFERENCES [app].[right_side]([id]);
            ALTER TABLE [app].[left_side] WITH NOCHECK ADD CONSTRAINT [FK_left_right_untrusted] FOREIGN KEY ([untrusted_right_id]) REFERENCES [app].[right_side]([id]);
            ALTER TABLE [app].[left_side] ADD CONSTRAINT [FK_left_right_disabled] FOREIGN KEY ([disabled_right_id]) REFERENCES [app].[right_side]([id]);
            ALTER TABLE [app].[left_side] NOCHECK CONSTRAINT [FK_left_right_disabled];
            ALTER TABLE [app].[left_side] NOCHECK CONSTRAINT [CK_left_disabled];
            ALTER TABLE [app].[left_side] NOCHECK CONSTRAINT [CK_left_untrusted];
            ALTER TABLE [app].[left_side] WITH NOCHECK CHECK CONSTRAINT [CK_left_untrusted];
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions { MaxAttempts = 1 },
            AbortToken
        );

        await _ExecuteAsync(
            connection,
            """
            INSERT INTO [app].[left_side] ([id], [right_id], [untrusted_right_id], [disabled_right_id], [score], [rating]) VALUES (1, NULL, NULL, 999, -5, 1);
            INSERT INTO [app].[right_side] ([id], [left_id]) VALUES (1, 1);
            UPDATE [app].[left_side] SET [right_id] = 1, [untrusted_right_id] = 1 WHERE [id] = 1;
            """
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "[app].[left_side]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[right_side]")).Should().Be(0);

        // Disabled CHECK and FK constraints must remain disabled.
        Convert
            .ToBoolean(
                await _ScalarAsync(
                    connection,
                    "SELECT is_disabled FROM sys.check_constraints WHERE name = N'CK_left_disabled';"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .BeTrue();
        Convert
            .ToBoolean(
                await _ScalarAsync(
                    connection,
                    "SELECT is_disabled FROM sys.foreign_keys WHERE name = N'FK_left_right_disabled';"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .BeTrue();

        // Untrusted CHECK and FK constraints must remain untrusted.
        Convert
            .ToBoolean(
                await _ScalarAsync(
                    connection,
                    "SELECT is_not_trusted FROM sys.check_constraints WHERE name = N'CK_left_untrusted';"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .BeTrue();
        Convert
            .ToBoolean(
                await _ScalarAsync(
                    connection,
                    "SELECT is_not_trusted FROM sys.foreign_keys WHERE name = N'FK_left_right_untrusted';"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .BeTrue();

        // Trusted in-cycle FKs must remain trusted.
        Convert
            .ToBoolean(
                await _ScalarAsync(
                    connection,
                    "SELECT is_not_trusted FROM sys.foreign_keys WHERE name = N'FK_left_right_trusted';"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .BeFalse();
        Convert
            .ToBoolean(
                await _ScalarAsync(
                    connection,
                    "SELECT is_not_trusted FROM sys.foreign_keys WHERE name = N'FK_right_left_trusted';"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task should_order_deletes_across_cascading_preserved_tables_on_sql_server()
    {
        var db = fixture.DerivedDatabaseName("cascade_p");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(connection, "CREATE SCHEMA [app];");
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [app].[alpha_parent] ([id] int PRIMARY KEY);
            CREATE TABLE [app].[mid_preserved] (
                [id] int PRIMARY KEY,
                [parent_id] int NOT NULL REFERENCES [app].[alpha_parent]([id]) ON DELETE CASCADE
            );
            CREATE TABLE [app].[zebra_child] (
                [id] int PRIMARY KEY,
                [mid_id] int NOT NULL REFERENCES [app].[mid_preserved]([id]) ON DELETE NO ACTION
            );
            INSERT INTO [app].[alpha_parent] VALUES (1);
            INSERT INTO [app].[mid_preserved] VALUES (10, 1);
            INSERT INTO [app].[zebra_child] VALUES (100, 10);
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions
            {
                TablesToPreserve = [new DatabaseTable("app", "mid_preserved")],
                MaxAttempts = 1,
            },
            AbortToken
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "[app].[zebra_child]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[alpha_parent]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[mid_preserved]")).Should().Be(0);
    }

    [Fact]
    public async Task should_break_cycle_crossing_a_cascading_preserved_table_and_restore_bridge_constraint_on_sql_server()
    {
        var db = fixture.DerivedDatabaseName("cascade_cyc");
        await fixture.CreateDatabaseAsync(db, AbortToken);
        await using var connection = await _OpenAsync(db);

        await _ExecuteAsync(connection, "CREATE SCHEMA [app];");
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [app].[alpha_parent] ([id] int PRIMARY KEY, [zebra_id] int NULL);
            CREATE TABLE [app].[mid_preserved] (
                [id] int PRIMARY KEY,
                [parent_id] int NOT NULL REFERENCES [app].[alpha_parent]([id]) ON DELETE CASCADE
            );
            CREATE TABLE [app].[zebra_child] (
                [id] int PRIMARY KEY,
                [mid_id] int NOT NULL CONSTRAINT [FK_zebra_mid_bridge] REFERENCES [app].[mid_preserved]([id]) ON DELETE NO ACTION
            );
            ALTER TABLE [app].[alpha_parent]
                ADD CONSTRAINT [FK_alpha_zebra] FOREIGN KEY ([zebra_id]) REFERENCES [app].[zebra_child]([id]);
            INSERT INTO [app].[alpha_parent] VALUES (1, NULL);
            INSERT INTO [app].[mid_preserved] VALUES (10, 1);
            INSERT INTO [app].[zebra_child] VALUES (100, 10);
            UPDATE [app].[alpha_parent] SET [zebra_id] = 100 WHERE [id] = 1;
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions
            {
                TablesToPreserve = [new DatabaseTable("app", "mid_preserved")],
                MaxAttempts = 1,
            },
            AbortToken
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "[app].[zebra_child]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[alpha_parent]")).Should().Be(0);
        (await _CountAsync(connection, "[app].[mid_preserved]")).Should().Be(0);

        Convert
            .ToBoolean(
                await _ScalarAsync(
                    connection,
                    "SELECT is_disabled FROM sys.foreign_keys WHERE name = N'FK_zebra_mid_bridge';"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .BeFalse();
        Convert
            .ToBoolean(
                await _ScalarAsync(
                    connection,
                    "SELECT is_not_trusted FROM sys.foreign_keys WHERE name = N'FK_zebra_mid_bridge';"
                ),
                CultureInfo.InvariantCulture
            )
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task should_preserve_foreign_key_ordering_on_case_sensitive_collation_with_same_name_tables()
    {
        var db = fixture.DerivedDatabaseName("cs_collation");
        await using (var admin = new SqlConnection(fixture.AdminConnectionString))
        {
            await admin.OpenAsync(AbortToken);
            await _ExecuteAsync(admin, $"CREATE DATABASE [{db}] COLLATE SQL_Latin1_General_CP1_CS_AS;");
        }

        await using var connection = await _OpenAsync(db);
        await _ExecuteAsync(
            connection,
            """
            CREATE TABLE [dbo].[Orders] ([id] int PRIMARY KEY);
            CREATE TABLE [dbo].[orders] ([id] int PRIMARY KEY);
            CREATE TABLE [dbo].[z_items_upper] ([id] int PRIMARY KEY, [order_id] int NOT NULL REFERENCES [dbo].[Orders]([id]));
            CREATE TABLE [dbo].[z_items_lower] ([id] int PRIMARY KEY, [order_id] int NOT NULL REFERENCES [dbo].[orders]([id]));
            INSERT INTO [dbo].[Orders] VALUES (1);
            INSERT INTO [dbo].[orders] VALUES (2);
            INSERT INTO [dbo].[z_items_upper] VALUES (10, 1);
            INSERT INTO [dbo].[z_items_lower] VALUES (20, 2);
            """
        );

        var reset = await DatabaseReset.CreateAsync(
            connection,
            new DatabaseResetOptions { MaxAttempts = 1 },
            AbortToken
        );

        await reset.ResetAsync(connection, AbortToken);

        (await _CountAsync(connection, "[dbo].[z_items_upper]")).Should().Be(0);
        (await _CountAsync(connection, "[dbo].[z_items_lower]")).Should().Be(0);
        (await _CountAsync(connection, "[dbo].[Orders]")).Should().Be(0);
        (await _CountAsync(connection, "[dbo].[orders]")).Should().Be(0);
    }

    private async Task<SqlConnection> _OpenAsync(string database)
    {
        var connection = new SqlConnection(fixture.ConnectionStringFor(database));
        await connection.OpenAsync(AbortToken);
        return connection;
    }

    private static async Task<long> _CountAsync(SqlConnection connection, string table)
    {
        return Convert.ToInt64(
            await _ScalarAsync(connection, $"SELECT COUNT(*) FROM {table};"),
            CultureInfo.InvariantCulture
        );
    }

    private static async Task<object?> _ScalarAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(AbortToken);
    }

    private static async Task _ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(AbortToken);
    }
}
