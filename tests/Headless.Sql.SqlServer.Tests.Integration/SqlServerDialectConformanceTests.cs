// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_to_hold_a_scope_from_a_snapshot_older_than_its_last_hold(bool rowIsOlder)
    {
        await _ExecuteAsync("IF DB_ID() > 4 ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");

        var fault = await HoldFromStaleSnapshotAsync(IsolationLevel.Snapshot, rowIsOlder);

        // The engine reports an update conflict (3960) when it meets the newer row; an update that only finds no row
        // is reported by the hold.
        fault
            .Should()
            .Match(x => x is DBConcurrencyException || (x is SqlException && ((SqlException)x).Number == 3960));
    }

    [Fact]
    public async Task should_hold_unrelated_scopes_at_once_after_a_plan_was_compiled_on_an_empty_table()
    {
        // given: the scope table's own shape, a heap with a nonclustered key, whose first hold compiles the plan
        var name = $"Scopes{Guid.NewGuid():N}";
        var table = Dialect.Qualify("KitConformance", name);
        await _ExecuteAsync(
            $"""
            IF SCHEMA_ID(N'KitConformance') IS NULL EXEC(N'CREATE SCHEMA [KitConformance]');
            CREATE TABLE {table} ([Key] nvarchar(64) NOT NULL PRIMARY KEY NONCLUSTERED, [Value] bigint NOT NULL);
            """
        );

        foreach (var scope in (string[])["a", "b", "c"])
        {
            await using var seeder = new SqlConnection(ConnectionString);
            await seeder.OpenAsync(AbortToken);
            await using var seed = await seeder.BeginTransactionAsync(AbortToken);
            await HoldAsync(seeder, seed, table, scope);
            await seed.CommitAsync(AbortToken);
        }

        await using var holder = new SqlConnection(ConnectionString);
        await holder.OpenAsync(AbortToken);
        await using var held = await holder.BeginTransactionAsync(AbortToken);
        await HoldAsync(holder, held, table, "b");

        // when: a scan would wait here for the held row
        await using var other = new SqlConnection(ConnectionString);
        await other.OpenAsync(AbortToken);
        await using var transaction = (SqlTransaction)await other.BeginTransactionAsync(AbortToken);
        await using (var command = other.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "SET LOCK_TIMEOUT 0";
            await command.ExecuteNonQueryAsync(AbortToken);
        }

        var act = async () => await HoldAsync(other, transaction, table, "a", "c");

        // then
        await act.Should().NotThrowAsync();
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
        await using var insertTx = (SqlTransaction)await connection.BeginTransactionAsync(AbortToken);
        await using var insert = connection.CreateCommand();
        insert.Transaction = insertTx;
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
        await using (var reader = await insert.ExecuteReaderAsync(AbortToken))
        {
            // then
            (await reader.ReadAsync(AbortToken)).Should().BeTrue();
            reader.GetBoolean(0).Should().BeTrue();
            reader.GetString(1).Should().Be("new");
            reader.GetInt64(2).Should().Be(7);
        }

        await insertTx.CommitAsync(AbortToken);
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
        await using var secondTx = (SqlTransaction)await second.BeginTransactionAsync(AbortToken);
        var applied = await insertAsync(second, secondTx, key: "second", owner: "z");
        await secondTx.CommitAsync(AbortToken);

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

    [Fact]
    public async Task should_return_not_inserted_and_keep_transaction_alive_when_snapshot_insert_if_absent_meets_a_newer_row()
    {
        await _ExecuteAsync("IF DB_ID() > 4 ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
        var name = $"SnapIns{Guid.NewGuid():N}";
        var table = Dialect.Qualify("KitConformance", name);
        await _ExecuteAsync(CreateTableSql("KitConformance", name));
        var insertSql = Dialect.Render(
            new SqlInsertIfAbsent(table, [new SqlKeyColumn("[Key]", "k")], ["[Value]"], ["@v"], ["[Value]"])
        );

        await using var stale = new SqlConnection(ConnectionString);
        await stale.OpenAsync(AbortToken);
        await using var staleTx = (SqlTransaction)
            await stale.BeginTransactionAsync(IsolationLevel.Snapshot, AbortToken);
        await using (var pin = new SqlCommand($"SELECT COUNT(*) FROM {table}", stale, staleTx))
        {
            _ = await pin.ExecuteScalarAsync(AbortToken);
        }

        // Another transaction commits the key after the snapshot began.
        await _ExecuteAsync($"INSERT INTO {table} ([Key], [Value]) VALUES ('dup', 1)");

        // REPEATABLEREAD on the existence check reports not-inserted without aborting the SNAPSHOT caller with 3960.
        await using (var cmd = new SqlCommand(insertSql, stale, staleTx))
        {
            Dialect.AddParameter(cmd, "k", SqlColumnType.KeyText(64), "dup");
            Dialect.AddParameter(cmd, "v", SqlColumnType.Int64, 9L);
            await using var reader = await cmd.ExecuteReaderAsync(AbortToken);
            (await reader.ReadAsync(AbortToken)).Should().BeTrue();
            reader.GetBoolean(0).Should().BeFalse();
        }

        await using (var state = new SqlCommand("SELECT XACT_STATE()", stale, staleTx))
        {
            Convert.ToInt32(await state.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture).Should().Be(1);
        }

        await staleTx.CommitAsync(AbortToken);
    }

    [Fact]
    public async Task should_upsert_crossed_gap_keys_under_serializable_without_deadlocking()
    {
        var name = $"SerCross{Guid.NewGuid():N}";
        var table = Dialect.Qualify("KitConformance", name);
        await _ExecuteAsync(CreateTableSql("KitConformance", name));
        await _ExecuteAsync($"INSERT INTO {table} ([Key], [Value]) VALUES ('m', 1), ('zz', 1)");

        var sql = Dialect.Render(
            new SqlUpsert(
                table,
                [new SqlKeyColumn("[Key]", "k")],
                ["[Value]"],
                ["1"],
                "[Value] = {stored}.[Value] + 1",
                Guard: null,
                ["[Value]"]
            )
        );
        var rendezvous = new Nito.AsyncEx.AsyncCountdownEvent(2);

        async Task runAsync(string firstKey, string secondKey)
        {
            await using var conn = new SqlConnection(ConnectionString);
            await conn.OpenAsync(AbortToken);
            await using var tx = (SqlTransaction)
                await conn.BeginTransactionAsync(IsolationLevel.Serializable, AbortToken);

            await upsertAsync(conn, tx, firstKey);
            rendezvous.Signal();
            await rendezvous.WaitAsync(AbortToken).WaitAsync(TimeSpan.FromSeconds(30), AbortToken);
            await upsertAsync(conn, tx, secondKey);
            await tx.CommitAsync(AbortToken);
        }

        async Task upsertAsync(SqlConnection conn, SqlTransaction tx, string key)
        {
            await using var cmd = new SqlCommand(sql, conn, tx);
            Dialect.AddParameter(cmd, "k", SqlColumnType.KeyText(64), key);
            var outcome = await SqlUpsertCommand.ExecuteAsync(
                cmd,
                static (r, _) => ValueTask.FromResult(r.GetInt64(1)),
                AbortToken
            );
            outcome.Outcome.Should().Be(SqlUpsertOutcome.Inserted);
        }

        await Task.WhenAll(
            Task.Run(() => runAsync("b", "x"), AbortToken),
            Task.Run(() => runAsync("y", "a"), AbortToken)
        );
    }

    [Fact]
    public async Task should_fail_fast_with_51004_without_leaking_a_transaction_when_absent_key_write_runs_outside_a_transaction()
    {
        var name = $"NoTran{Guid.NewGuid():N}";
        var table = Dialect.Qualify("KitConformance", name);
        await _ExecuteAsync(CreateTableSql("KitConformance", name));
        var sql = Dialect.Render(
            new SqlInsertIfAbsent(table, [new SqlKeyColumn("[Key]", "k")], ["[Value]"], ["1"], ["[Value]"])
        );

        await using var conn = new SqlConnection(ConnectionString);
        await conn.OpenAsync(AbortToken);
        await using var cmd = new SqlCommand(sql, conn);
        Dialect.AddParameter(cmd, "k", SqlColumnType.KeyText(64), "absent");

        var act = async () => await cmd.ExecuteScalarAsync(AbortToken);
        (await act.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51004);

        await using var check = new SqlCommand("SELECT @@TRANCOUNT", conn);
        Convert.ToInt32(await check.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture).Should().Be(0);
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
