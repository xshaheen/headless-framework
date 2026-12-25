// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Headless.Sql.SqlServer;
using Microsoft.Data.SqlClient;
using Tests.TestSetup;

namespace Tests;

[Collection<SqlServerTestFixture>]
public sealed class SqlServerDialectConformanceTests(SqlServerTestFixture fixture) : SqlDialectConformanceTests
{
    protected override ISqlDialect Dialect => SqlServerDialect.Instance;

    protected override string ConnectionString => fixture.ConnectionString;

    protected override string EngineClockSql => "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), 0)";

    protected override string CreateTableSql(string schema, string table)
    {
        return $"""
            IF SCHEMA_ID(N'{schema}') IS NULL EXEC(N'CREATE SCHEMA [{schema}]');
            CREATE TABLE [{schema}].[{table}] (
                [Key] nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
                [Value] bigint NOT NULL,
                [Flag] bit NULL,
                [Id] uniqueidentifier NULL,
                [Stamp] datetimeoffset(7) NULL,
                [Owner] nvarchar(64) NULL,
                [Payload] nvarchar(max) NULL
            );
            """;
    }

    protected override string CreatePartialKeySql(string table, string index)
    {
        return $"CREATE UNIQUE INDEX [{index}] ON {table} ([Owner]) WHERE [Flag] = 1;";
    }

    // The deadlock monitor always picks the session with the lower DEADLOCK_PRIORITY as the victim.
    protected override string DeadlockSurvivorSql => "SET DEADLOCK_PRIORITY HIGH";

    // A TRY/CATCH that swallows an error under XACT_ABORT ON leaves the transaction doomed rather than rolled back, and
    // the rest of the batch keeps running on it: the write is refused with 3930 instead of committing on its own.
    protected override IReadOnlyList<string> DoomThenWriteBatches(string insertAfter)
    {
        return [$"SET XACT_ABORT ON; BEGIN TRY SELECT 1 / 0; END TRY BEGIN CATCH END CATCH; {insertAfter};"];
    }

    [Fact]
    public override Task should_retry_engine_chosen_deadlock_victims_and_apply_each_call_once()
    {
        return base.should_retry_engine_chosen_deadlock_victims_and_apply_each_call_once();
    }

    [Fact]
    public override Task should_surface_the_deadlock_after_the_attempt_cap_and_apply_nothing()
    {
        return base.should_surface_the_deadlock_after_the_attempt_cap_and_apply_nothing();
    }

    [Fact]
    public async Task should_insert_an_absent_key_while_another_transaction_holds_an_unrelated_row()
    {
        // given: a nearly empty table, where scanning it costs the optimizer less than a seek and a lookup
        var name = $"Absent{Guid.NewGuid():N}";
        var table = Dialect.Qualify("KitConformance", name);
        await _ExecuteAsync(CreateTableSql("KitConformance", name));
        await _ExecuteAsync(CreatePartialKeySql(table, $"Ux{name}"));
        await _ExecuteAsync($"INSERT INTO {table} ([Key], [Value], [Flag], [Owner]) VALUES ('held', 1, 1, 'other')");

        await using var holder = new SqlConnection(ConnectionString);
        await holder.OpenAsync(AbortToken);
        await using var transaction = await holder.BeginTransactionAsync(AbortToken);
        await using (var update = holder.CreateCommand())
        {
            update.Transaction = (SqlTransaction)transaction;
            update.CommandText = $"UPDATE {table} SET [Value] = 2 WHERE [Key] = 'held'";
            await update.ExecuteNonQueryAsync(AbortToken);
        }

        // when
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var insert = connection.CreateCommand();
        insert.CommandTimeout = 5;
        insert.CommandText = Dialect.Render(
            new SqlInsertIfAbsent(
                table,
                [new SqlKeyColumn("[Owner]", "o")],
                ["[Key]", "[Value]", "[Flag]"],
                ["@k", "7", "1"],
                ["[Key]", "[Value]"],
                "[Flag] = 1"
            )
        );
        Dialect.AddParameter(insert, "k", SqlColumnType.KeyText(64), "new");
        Dialect.AddParameter(insert, "o", SqlColumnType.Text(64), "owner");
        await using var reader = await insert.ExecuteReaderAsync(AbortToken);

        // then
        (await reader.ReadAsync(AbortToken)).Should().BeTrue();
        reader.GetBoolean(0).Should().BeTrue();
        reader.GetString(1).Should().Be("new");
        reader.GetInt64(2).Should().Be(7);
    }

    [Fact]
    public async Task should_insert_an_absent_key_while_an_uncommitted_insert_holds_another_key_range()
    {
        // given: a key index whose filter tests a column it does not carry, so confirming a match costs a lookup and,
        // on a nearly empty table, scanning the clustered index costs the optimizer less
        var name = $"Range{Guid.NewGuid():N}";
        var table = Dialect.Qualify("KitConformance", name);
        await _ExecuteAsync(CreateTableSql("KitConformance", name));
        await _ExecuteAsync(
            $"CREATE UNIQUE INDEX [Ux{name}] ON {table} ([Owner]) WHERE [Flag] = 1 AND [Stamp] IS NULL;"
        );

        // The stored key sits between the two inserted ones, so their key ranges do not touch.
        await _ExecuteAsync($"INSERT INTO {table} ([Key], [Value], [Flag], [Owner]) VALUES ('stored', 1, 1, 'm')");

        await using var first = new SqlConnection(ConnectionString);
        await first.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await first.BeginTransactionAsync(AbortToken);
        (await insertAsync(first, transaction, key: "first", owner: "a")).Should().BeTrue();

        // when
        await using var second = new SqlConnection(ConnectionString);
        await second.OpenAsync(AbortToken);
        var applied = await insertAsync(second, transaction: null, key: "second", owner: "z");

        // then
        applied.Should().BeTrue();

        async Task<bool> insertAsync(SqlConnection connection, SqlTransaction? transaction, string key, string owner)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandTimeout = 5;
            insert.CommandText = Dialect.Render(
                new SqlInsertIfAbsent(
                    table,
                    [new SqlKeyColumn("[Owner]", "o")],
                    ["[Key]", "[Value]", "[Flag]"],
                    ["@k", "7", "1"],
                    [],
                    "[Flag] = 1 AND [Stamp] IS NULL"
                )
            );
            Dialect.AddParameter(insert, "k", SqlColumnType.KeyText(64), key);
            Dialect.AddParameter(insert, "o", SqlColumnType.Text(64), owner);

            return (bool)(await insert.ExecuteScalarAsync(AbortToken))!;
        }
    }

    private async Task _ExecuteAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(AbortToken);
    }
}
