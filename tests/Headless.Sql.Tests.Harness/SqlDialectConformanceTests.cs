// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Buffers;
using System.Data;
using System.Data.Common;
using System.Globalization;
using Headless.Primitives;
using Headless.Sql;
using Headless.Testing.Tests;
using Nito.AsyncEx;

namespace Tests;

/// <summary>
/// Runs every dialect statement shape against a real engine, with the same assertions on each, so the two dialects
/// cannot disagree on what a shape does.
/// </summary>
public abstract class SqlDialectConformanceTests : TestBase
{
    // Bounds every wait on the other party, so a call that fails before its rendezvous fails the test, never hangs it.
    private static readonly TimeSpan _RendezvousTimeout = TimeSpan.FromSeconds(30);

    private int _table;

    protected abstract ISqlDialect Dialect { get; }

    protected abstract string ConnectionString { get; }

    /// <summary>Creates <paramref name="table" /> with the key, value, flag, id, stamp, and owner columns.</summary>
    protected abstract string CreateTableSql(string schema, string table);

    /// <summary>
    /// The batches that fail inside a transaction and then write <paramref name="insertAfter" /> on it, in the shape
    /// the engine dooms rather than rolls back: the last batch's write must be refused.
    /// </summary>
    protected abstract IReadOnlyList<string> DoomThenWriteBatches(string insertAfter);

    /// <summary>
    /// Whether the engine admits one write transaction at a time (SQLite), so a second claimer cannot begin while the
    /// first holds its rows and the two claims race as whole transactions instead.
    /// </summary>
    protected virtual bool SerializesWriteTransactions => false;

    /// <summary>
    /// Creates a unique index named <paramref name="index" /> over the owner column of <paramref name="table" />,
    /// covering only rows whose flag is set and written with the dialect's boolean literal, as a partial key.
    /// </summary>
    protected abstract string CreatePartialKeySql(string table, string index);

    /// <summary>
    /// A statement, run first inside a transaction, that makes the engine pick the other transaction as the victim of
    /// any deadlock this one joins, so a test can force a deadlock on every attempt of an autonomous call.
    /// </summary>
    protected abstract string DeadlockSurvivorSql { get; }

    /// <summary>
    /// A query for the engine's current UTC instant, written in the engine's own SQL rather than rendered by the
    /// dialect, so a dialect that stamps the wrong clock cannot agree with itself.
    /// </summary>
    protected abstract string EngineClockSql { get; }

    private string _Column(string pascal) => Dialect.Quote(Dialect.Name(pascal));

    [Fact]
    public virtual async Task should_insert_then_update_and_report_which()
    {
        var table = await _CreateTableAsync();

        var first = await _UpsertAsync(table, "k", increment: 1, guardBelow: null);
        var second = await _UpsertAsync(table, "k", increment: 1, guardBelow: null);

        first
            .Match((value, outcome) => (outcome, value), () => (SqlUpsertOutcome.Refused, -1L))
            .Should()
            .Be((SqlUpsertOutcome.Inserted, 1L));
        second
            .Match((value, outcome) => (outcome, value), () => (SqlUpsertOutcome.Refused, -1L))
            .Should()
            .Be((SqlUpsertOutcome.Updated, 2L));
    }

    [Fact]
    public virtual async Task should_refuse_an_update_the_guard_rejects_and_write_nothing()
    {
        var table = await _CreateTableAsync();
        _ = await _UpsertAsync(table, "k", increment: 5, guardBelow: null);

        var refused = await _UpsertAsync(table, "k", increment: 1, guardBelow: 5);

        refused.Outcome.Should().Be(SqlUpsertOutcome.Refused);
        (await _ReadValueAsync(table, "k")).Should().Be(5);
    }

    [Fact]
    public virtual async Task should_insert_exactly_once_when_racers_upsert_one_key()
    {
        const int racers = 16;
        var table = await _CreateTableAsync();

        var outcomes = await Task.WhenAll(
            Enumerable.Range(0, racers).Select(_ => Task.Run(() => _UpsertAsync(table, "hot", 1, null), AbortToken))
        );

        outcomes.Count(o => o.Outcome == SqlUpsertOutcome.Inserted).Should().Be(1);
        outcomes.Count(o => o.Outcome == SqlUpsertOutcome.Updated).Should().Be(racers - 1);
        (await _ReadValueAsync(table, "hot")).Should().Be(racers);
    }

    [Fact]
    public virtual async Task should_upsert_disjoint_keys_concurrently_across_rollbacks_without_deadlocking()
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        const int workers = 20;
        const int rounds = 5;

        for (var round = 0; round < rounds; round++)
        {
            var table = await _CreateTableAsync();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = workers;

            await Task.WhenAll(
                Enumerable
                    .Range(0, workers)
                    .Select(index =>
                        Task.Run(
                            async () =>
                            {
                                var key = $"tenant-{index}";
                                await using var connection = await _OpenAsync();

                                if (Interlocked.Decrement(ref ready) == 0)
                                {
                                    start.TrySetResult();
                                }

                                await start.Task.WaitAsync(_RendezvousTimeout, AbortToken);

                                await using (var attempt1 = await connection.BeginTransactionAsync(AbortToken))
                                {
                                    var first = await _UpsertInTransactionAsync(
                                        connection,
                                        attempt1,
                                        table,
                                        key,
                                        increment: 1,
                                        guardBelow: null
                                    );
                                    first.Outcome.Should().Be(SqlUpsertOutcome.Inserted);
                                    await attempt1.RollbackAsync(AbortToken);
                                }

                                await using var attempt2 = await connection.BeginTransactionAsync(AbortToken);
                                var second = await _UpsertInTransactionAsync(
                                    connection,
                                    attempt2,
                                    table,
                                    key,
                                    increment: 1,
                                    guardBelow: null
                                );
                                second.Outcome.Should().Be(SqlUpsertOutcome.Inserted);
                                await attempt2.CommitAsync(AbortToken);
                            },
                            AbortToken
                        )
                    )
            );

            for (var index = 0; index < workers; index++)
            {
                (await _ReadValueAsync(table, $"tenant-{index}")).Should().Be(1);
            }
        }
    }

    [Fact]
    public virtual async Task should_insert_absent_disjoint_keys_concurrently_across_rollbacks_without_deadlocking()
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        const int workers = 20;
        const int rounds = 5;

        for (var round = 0; round < rounds; round++)
        {
            var table = await _CreateTableAsync();
            var sql = Dialect.Render(
                new SqlInsertIfAbsent(
                    table,
                    [new SqlKeyColumn(_Column("Key"), "k")],
                    [_Column("Value")],
                    ["1"],
                    [_Column("Value")]
                )
            );
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = workers;

            await Task.WhenAll(
                Enumerable
                    .Range(0, workers)
                    .Select(index =>
                        Task.Run(
                            async () =>
                            {
                                var key = $"tenant-{index}";
                                await using var connection = await _OpenAsync();

                                if (Interlocked.Decrement(ref ready) == 0)
                                {
                                    start.TrySetResult();
                                }

                                await start.Task.WaitAsync(_RendezvousTimeout, AbortToken);

                                await using (var attempt1 = await connection.BeginTransactionAsync(AbortToken))
                                {
                                    (await _InsertKeyIfAbsentAsync(connection, attempt1, sql, key)).Should().BeTrue();
                                    await attempt1.RollbackAsync(AbortToken);
                                }

                                await using var attempt2 = await connection.BeginTransactionAsync(AbortToken);
                                (await _InsertKeyIfAbsentAsync(connection, attempt2, sql, key)).Should().BeTrue();
                                await attempt2.CommitAsync(AbortToken);
                            },
                            AbortToken
                        )
                    )
            );

            for (var index = 0; index < workers; index++)
            {
                (await _ReadValueAsync(table, $"tenant-{index}")).Should().Be(1);
            }
        }
    }

    [Fact]
    public virtual async Task should_insert_disjoint_key_lists_concurrently_across_rollbacks_without_deadlocking()
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        const int workers = 20;
        const int rounds = 5;
        var type = SqlColumnType.KeyText(64);

        for (var round = 0; round < rounds; round++)
        {
            var table = await _CreateTableAsync();
            var indexName = Dialect.Quote(Dialect.Name($"UxList{Guid.NewGuid():N}"));
            await _ExecuteAsync(
                $"CREATE UNIQUE INDEX {indexName} ON {table} ({_Column("Value")}, {_Column("Key")});",
                _ => { }
            );
            var sql = Dialect.Render(
                new SqlInsertListIfAbsent(
                    table,
                    [new SqlKeyColumn(_Column("Value"), "v")],
                    new SqlKeyColumn(_Column("Key"), "keys"),
                    type,
                    new SqlKeyIndex(indexName, [_Column("Value"), _Column("Key")])
                )
            );
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ready = workers;

            await Task.WhenAll(
                Enumerable
                    .Range(0, workers)
                    .Select(index =>
                        Task.Run(
                            async () =>
                            {
                                string[] keys = [$"tenant-{index}-a", $"tenant-{index}-b"];
                                await using var connection = await _OpenAsync();

                                if (Interlocked.Decrement(ref ready) == 0)
                                {
                                    start.TrySetResult();
                                }

                                await start.Task.WaitAsync(_RendezvousTimeout, AbortToken);

                                await using (var attempt1 = await connection.BeginTransactionAsync(AbortToken))
                                {
                                    (await _InsertKeyListAsync(connection, attempt1, sql, index, type, keys))
                                        .Should()
                                        .Be(2);
                                    await attempt1.RollbackAsync(AbortToken);
                                }

                                await using var attempt2 = await connection.BeginTransactionAsync(AbortToken);
                                (await _InsertKeyListAsync(connection, attempt2, sql, index, type, keys))
                                    .Should()
                                    .Be(2);
                                await attempt2.CommitAsync(AbortToken);
                            },
                            AbortToken
                        )
                    )
            );

            (await _KeysAsync(table, "", _ => { })).Should().HaveCount(workers * 2);
        }
    }

    [Fact]
    public virtual async Task should_upsert_crossed_gap_keys_in_two_transactions_without_deadlocking()
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        // Deterministic crossed-gap shape: seed "m" and "zz" to create two B-tree gaps; T1 inserts "b" then "x"
        // while T2 inserts "y" then "a". Key-range locks (HOLDLOCK) deadlock 100% of the time here.
        var table = await _CreateTableAsync();
        _ = await _UpsertAsync(table, "m", increment: 1, guardBelow: null);
        _ = await _UpsertAsync(table, "zz", increment: 1, guardBelow: null);
        var rendezvous = new AsyncCountdownEvent(2);

        async Task runAsync(string firstKey, string secondKey)
        {
            await using var connection = await _OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(AbortToken);
            (await _UpsertInTransactionAsync(connection, transaction, table, firstKey, 1, null))
                .Outcome.Should()
                .Be(SqlUpsertOutcome.Inserted);
            rendezvous.Signal();
            await rendezvous.WaitAsync(AbortToken).WaitAsync(_RendezvousTimeout, AbortToken);
            (await _UpsertInTransactionAsync(connection, transaction, table, secondKey, 1, null))
                .Outcome.Should()
                .Be(SqlUpsertOutcome.Inserted);
            await transaction.CommitAsync(AbortToken);
        }

        await Task.WhenAll(
            Task.Run(() => runAsync("b", "x"), AbortToken),
            Task.Run(() => runAsync("y", "a"), AbortToken)
        );

        (await _ReadValueAsync(table, "a")).Should().Be(1);
        (await _ReadValueAsync(table, "b")).Should().Be(1);
        (await _ReadValueAsync(table, "x")).Should().Be(1);
        (await _ReadValueAsync(table, "y")).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_insert_absent_crossed_gap_keys_in_two_transactions_without_deadlocking()
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        var table = await _CreateTableAsync();
        _ = await _UpsertAsync(table, "m", increment: 1, guardBelow: null);
        _ = await _UpsertAsync(table, "zz", increment: 1, guardBelow: null);
        var sql = Dialect.Render(
            new SqlInsertIfAbsent(
                table,
                [new SqlKeyColumn(_Column("Key"), "k")],
                [_Column("Value")],
                ["1"],
                [_Column("Value")]
            )
        );
        var rendezvous = new AsyncCountdownEvent(2);

        async Task runAsync(string firstKey, string secondKey)
        {
            await using var connection = await _OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(AbortToken);
            (await _InsertKeyIfAbsentAsync(connection, transaction, sql, firstKey)).Should().BeTrue();
            rendezvous.Signal();
            await rendezvous.WaitAsync(AbortToken).WaitAsync(_RendezvousTimeout, AbortToken);
            (await _InsertKeyIfAbsentAsync(connection, transaction, sql, secondKey)).Should().BeTrue();
            await transaction.CommitAsync(AbortToken);
        }

        await Task.WhenAll(
            Task.Run(() => runAsync("b", "x"), AbortToken),
            Task.Run(() => runAsync("y", "a"), AbortToken)
        );

        (await _ReadValueAsync(table, "a")).Should().Be(1);
        (await _ReadValueAsync(table, "b")).Should().Be(1);
        (await _ReadValueAsync(table, "x")).Should().Be(1);
        (await _ReadValueAsync(table, "y")).Should().Be(1);
    }

    [Fact]
    public virtual async Task should_insert_crossed_gap_key_lists_in_two_transactions_without_deadlocking()
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        var table = await _CreateTableAsync();
        var indexName = Dialect.Quote(Dialect.Name($"UxCross{Guid.NewGuid():N}"));
        await _ExecuteAsync($"CREATE UNIQUE INDEX {indexName} ON {table} ({_Column("Value")}, {_Column("Key")});", _ =>
        { });
        var type = SqlColumnType.KeyText(64);
        var sql = Dialect.Render(
            new SqlInsertListIfAbsent(
                table,
                [new SqlKeyColumn(_Column("Value"), "v")],
                new SqlKeyColumn(_Column("Key"), "keys"),
                type,
                new SqlKeyIndex(indexName, [_Column("Value"), _Column("Key")])
            )
        );

        await using (var seed = await _OpenAsync())
        await using (var tx = await seed.BeginTransactionAsync(AbortToken))
        {
            (await _InsertKeyListAsync(seed, tx, sql, 10, type, ["seed-m"])).Should().Be(1);
            (await _InsertKeyListAsync(seed, tx, sql, 100, type, ["seed-zz"])).Should().Be(1);
            await tx.CommitAsync(AbortToken);
        }

        var rendezvous = new AsyncCountdownEvent(2);

        async Task runAsync(long firstParent, string firstKey, long secondParent, string secondKey)
        {
            await using var connection = await _OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(AbortToken);
            (await _InsertKeyListAsync(connection, transaction, sql, firstParent, type, [firstKey])).Should().Be(1);
            rendezvous.Signal();
            await rendezvous.WaitAsync(AbortToken).WaitAsync(_RendezvousTimeout, AbortToken);
            (await _InsertKeyListAsync(connection, transaction, sql, secondParent, type, [secondKey])).Should().Be(1);
            await transaction.CommitAsync(AbortToken);
        }

        await Task.WhenAll(
            Task.Run(() => runAsync(2, "b", 40, "x"), AbortToken),
            Task.Run(() => runAsync(50, "y", 1, "a"), AbortToken)
        );

        (await _KeysAsync(table, "", _ => { })).Should().BeEquivalentTo("a", "b", "seed-m", "seed-zz", "x", "y");
    }

    [Fact]
    public virtual async Task should_hold_a_scope_by_counting_its_revision_up()
    {
        var table = await _CreateTableAsync();

        for (var i = 0; i < 2; i++)
        {
            await using var connection = await _OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(AbortToken);
            await HoldAsync(connection, transaction, table, "scope", null, "");
            await transaction.CommitAsync(AbortToken);
        }

        (await _ReadValueAsync(table, "scope")).Should().Be(2);
        (await _ReadValueAsync(table, "")).Should().Be(2, "a null and an empty key are one scope, held once a call");
    }

    [Fact]
    public virtual async Task should_claim_at_most_the_batch_and_never_the_same_row_twice()
    {
        var table = await _CreateTableAsync();

        for (var i = 0; i < 10; i++)
        {
            _ = await _UpsertAsync(table, $"row-{i:D2}", increment: i, guardBelow: null);
        }

        if (SerializesWriteTransactions)
        {
            var racing = await Task.WhenAll(
                Task.Run(() => _ClaimInOwnTransactionAsync(table, "a", batch: 4), AbortToken),
                Task.Run(() => _ClaimInOwnTransactionAsync(table, "b", batch: 4), AbortToken)
            );

            racing[0].Should().HaveCount(4);
            racing[1].Should().HaveCount(4);
            racing[0].Should().NotIntersectWith(racing[1], "the second claim begins only after the first committed");
            racing[0]
                .Concat(racing[1])
                .Should()
                .BeEquivalentTo(Enumerable.Range(0, 8).Select(i => $"row-{i:D2}"), "claims visit rows in key order");

            return;
        }

        await using var first = await _OpenAsync();
        await using var second = await _OpenAsync();
        await using var firstTransaction = await first.BeginTransactionAsync(AbortToken);
        await using var secondTransaction = await second.BeginTransactionAsync(AbortToken);

        var claimedByFirst = await _ClaimAsync(first, firstTransaction, table, "a", batch: 4);
        var claimedBySecond = await _ClaimAsync(second, secondTransaction, table, "b", batch: 4);

        claimedByFirst.Should().HaveCount(4);
        claimedBySecond.Should().HaveCount(4);
        claimedByFirst.Should().NotIntersectWith(claimedBySecond, "a claim skips rows another claim has locked");
        claimedByFirst.Should().BeEquivalentTo(["row-00", "row-01", "row-02", "row-03"]);
    }

    [Fact]
    public virtual async Task should_match_list_parameters_of_every_kind_and_nothing_for_an_empty_list()
    {
        var table = await _CreateTableAsync();
        var id = Guid.NewGuid();
        var stamp = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.FromHours(3));
        await _ExecuteAsync(
            $"INSERT INTO {table} ({_Column("Key")}, {_Column("Value")}, {_Column("Flag")}, {_Column("Id")}, {_Column("Stamp")}) VALUES (@k, @v, @f, @i, @s)",
            command =>
            {
                Dialect.AddParameter(command, "k", SqlColumnType.KeyText(64), "listed");
                Dialect.AddParameter(command, "v", SqlColumnType.Int64, 42L);
                Dialect.AddParameter(command, "f", SqlColumnType.Boolean, true);
                Dialect.AddParameter(command, "i", SqlColumnType.Guid, id);
                Dialect.AddParameter(command, "s", SqlColumnType.Timestamp, stamp);
            }
        );

        (await _CountWhereInAsync(table, "Key", SqlColumnType.KeyText(64), new[] { "other", "listed" })).Should().Be(1);
        (await _CountWhereInAsync(table, "Value", SqlColumnType.Int64, new[] { 1L, 42L })).Should().Be(1);
        (await _CountWhereInAsync(table, "Flag", SqlColumnType.Boolean, new[] { true })).Should().Be(1);
        (await _CountWhereInAsync(table, "Id", SqlColumnType.Guid, new[] { Guid.NewGuid(), id })).Should().Be(1);
        (await _CountWhereInAsync(table, "Stamp", SqlColumnType.Timestamp, new[] { stamp.ToUniversalTime() }))
            .Should()
            .Be(1, "the same instant matches whatever offset it is written with");
        (await _CountWhereInAsync(table, "Key", SqlColumnType.KeyText(64), Array.Empty<string>())).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_match_tuple_lists_row_by_row_and_never_across_rows()
    {
        var table = await _CreateTableAsync();
        var id = Guid.NewGuid();
        var stamp = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);
        _ = await _UpsertAsync(table, "a", increment: 1, guardBelow: null);
        _ = await _UpsertAsync(table, "b", increment: 2, guardBelow: null);
        await _ExecuteAsync(
            $"UPDATE {table} SET {_Column("Id")} = @i, {_Column("Stamp")} = @s WHERE {_Column("Key")} = 'a'",
            command =>
            {
                Dialect.AddParameter(command, "i", SqlColumnType.Guid, id);
                Dialect.AddParameter(command, "s", SqlColumnType.Timestamp, stamp);
            }
        );
        SqlColumnType[] keyAndValue = [SqlColumnType.KeyText(64), SqlColumnType.Int64];

        // ("a", 2) must not match: "a" holds 1, and only "b" holds 2.
        (
            await _CountWhereInTuplesAsync(
                table,
                ["Key", "Value"],
                keyAndValue,
                [
                    ["a", 2L],
                    ["b", 2L],
                ]
            )
        )
            .Should()
            .Be(1);
        (
            await _CountWhereInTuplesAsync(
                table,
                ["Key", "Value"],
                keyAndValue,
                [
                    ["a", 1L],
                    ["b", 2L],
                ]
            )
        )
            .Should()
            .Be(2);
        (
            await _CountWhereInTuplesAsync(
                table,
                ["Id", "Stamp"],
                [SqlColumnType.Guid, SqlColumnType.Timestamp],
                [
                    [id, stamp.ToOffset(TimeSpan.FromHours(2))],
                ]
            )
        )
            .Should()
            .Be(1, "the same instant matches whatever offset it is written with");
        (await _CountWhereInTuplesAsync(table, ["Key", "Value"], keyAndValue, [])).Should().Be(0);
    }

    [Fact]
    public virtual async Task should_delete_by_the_database_clock_in_a_clocked_statement()
    {
        var table = await _CreateTableAsync();
        await _ExecuteAsync(
            Dialect.Render(
                new SqlClockedStatement(
                    $"INSERT INTO {table} ({_Column("Key")}, {_Column("Value")}, {_Column("Stamp")}) VALUES ('past', 0, {Dialect.ShiftByDuration(SqlDialectTokens.Now, "Age", subtract: true)}), ('future', 0, {Dialect.ShiftByDuration(SqlDialectTokens.Now, "Age")})"
                )
            ),
            command => Dialect.AddDuration(command, "Age", TimeSpan.FromHours(1))
        );

        await _ExecuteAsync(
            Dialect.Render(
                new SqlClockedStatement($"DELETE FROM {table} WHERE {_Column("Stamp")} < {SqlDialectTokens.Now}")
            ),
            _ => { }
        );

        (await _ReadValueAsync(table, "past")).Should().BeNull();
        (await _ReadValueAsync(table, "future")).Should().Be(0);
    }

    /// <summary>
    /// A one-row read may read the clock inline, so it must still read the clock when the statement runs, not when the
    /// transaction began: inside one transaction a row stamped by an earlier statement is already in the past.
    /// </summary>
    [Fact]
    public virtual async Task should_read_one_row_by_the_clock_at_the_statement_not_at_the_transaction_start()
    {
        var table = await _CreateTableAsync();
        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = Dialect.Render(
                new SqlClockedStatement(
                    $"INSERT INTO {table} ({_Column("Key")}, {_Column("Value")}, {_Column("Stamp")}) VALUES ('stamped', 0, {SqlDialectTokens.Now})"
                )
            );
            await insert.ExecuteNonQueryAsync(AbortToken);
        }

        // Far beyond every engine's timestamp precision, so the clock has moved past the stamp by the next statement.
        // real-wait: the stamp comes from the database server's clock, which no fake time provider can advance.
        await Task.Delay(TimeSpan.FromMilliseconds(50), AbortToken);

        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = Dialect.Render(
            new SqlClockedStatement(
                $"SELECT CASE WHEN {_Column("Stamp")} < {SqlDialectTokens.Now} THEN 1 ELSE 0 END FROM {table} WHERE {_Column("Key")} = 'stamped'"
            )
            {
                ReadsOneRow = true,
            }
        );

        Convert
            .ToInt32(await read.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture)
            .Should()
            .Be(1, "a clock frozen at the transaction start would still see the stamp as now");
    }

    [Fact]
    public virtual async Task should_insert_and_report_the_values_it_wrote()
    {
        var table = await _CreateTableAsync();
        await using var connection = await _OpenAsync();
        var before = await _ReadDatabaseNowAsync(connection);

        await using var command = connection.CreateCommand();
        command.CommandText = Dialect.Render(
            new SqlInsert(
                table,
                [_Column("Key"), _Column("Value"), _Column("Stamp")],
                ["@k", "@v", SqlDialectTokens.Now],
                [_Column("Key"), _Column("Stamp")]
            )
        );
        Dialect.AddParameter(command, "k", SqlColumnType.KeyText(64), "written");
        Dialect.AddParameter(command, "v", SqlColumnType.Int64, 7L);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        (await reader.ReadAsync(AbortToken)).Should().BeTrue();
        reader.GetString(0).Should().Be("written");
        (await reader.GetFieldValueAsync<DateTimeOffset>(1, AbortToken))
            .Should()
            .BeOnOrAfter(before, "the stamp is the database clock read by the insert");
        (await reader.ReadAsync(AbortToken)).Should().BeFalse();
    }

    [Fact]
    public virtual async Task should_lock_a_batch_in_order_and_skip_rows_another_transaction_holds()
    {
        var table = await _CreateTableAsync();

        for (var i = 0; i < 6; i++)
        {
            _ = await _UpsertAsync(table, $"row-{i:D2}", increment: i, guardBelow: null);
        }

        if (SerializesWriteTransactions)
        {
            // One write transaction at a time: there is no row to skip, because the second transaction cannot lock
            // anything while the first holds its batch. What holds is the order, the bound, and that exclusion.
            await using var holder = await _OpenAsync();
            await using var holding = await holder.BeginTransactionAsync(AbortToken);
            var held = await _LockBatchAsync(holder, holding, table, batch: 2);
            var waiting = Task.Run(() => _LockBatchInOwnTransactionAsync(table, batch: 2), AbortToken);
            // real-wait: a waiter blocked on a database lock raises no signal, so only a bounded wait shows it still waits.
            await Task.Delay(TimeSpan.FromMilliseconds(500), AbortToken);

            held.Should().Equal("row-00", "row-01");
            waiting.IsCompleted.Should().BeFalse("no other transaction can lock rows while the batch is held");

            await holding.CommitAsync(AbortToken);
            (await waiting.WaitAsync(_RendezvousTimeout, AbortToken)).Should().Equal("row-00", "row-01");

            return;
        }

        await using var first = await _OpenAsync();
        await using var second = await _OpenAsync();
        await using var firstTransaction = await first.BeginTransactionAsync(AbortToken);
        await using var secondTransaction = await second.BeginTransactionAsync(AbortToken);

        var lockedByFirst = await _LockBatchAsync(first, firstTransaction, table, batch: 2);
        var lockedBySecond = await _LockBatchAsync(second, secondTransaction, table, batch: 2);

        lockedByFirst.Should().Equal("row-00", "row-01");
        lockedBySecond.Should().Equal(["row-02", "row-03"], "a locked batch skips rows another transaction holds");
    }

    [Fact]
    public virtual async Task should_make_holders_of_one_transaction_lock_wait_in_turn()
    {
        var resource = $"conformance.{Guid.NewGuid():N}";
        await using var first = await _OpenAsync();
        await using var firstTransaction = await first.BeginTransactionAsync(AbortToken);
        await _TakeTransactionLockAsync(first, firstTransaction, resource);

        // On a thread of its own: SQLite's driver waits for the write lock synchronously inside the begin.
        var waiting = Task.Run(() => _TakeTransactionLockInOwnTransactionAsync(resource), AbortToken);
        // real-wait: a waiter blocked on a database lock raises no signal, so only a bounded wait shows it still waits.
        await Task.Delay(TimeSpan.FromMilliseconds(500), AbortToken);
        waiting.IsCompleted.Should().BeFalse("the lock is held until the first transaction ends");

        await firstTransaction.CommitAsync(AbortToken);
        await waiting;
    }

    [Fact]
    public virtual async Task should_execute_insert_if_absent_and_fenced_transition_with_empty_returning()
    {
        var table = await _CreateTableAsync();
        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = Dialect.Render(
                new SqlInsertIfAbsent(table, [new SqlKeyColumn(_Column("Key"), "k")], [_Column("Value")], ["@v"], [])
            );
            Dialect.AddParameter(insert, "k", SqlColumnType.KeyText(64), "empty-ret");
            Dialect.AddParameter(insert, "v", SqlColumnType.Int64, 1L);
            Convert
                .ToBoolean(await insert.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture)
                .Should()
                .BeTrue();
        }

        await using (var transition = connection.CreateCommand())
        {
            transition.Transaction = transaction;
            transition.CommandText = Dialect.Render(
                new SqlFencedTransition(
                    table,
                    [new SqlKeyColumn(_Column("Key"), "k")],
                    $"{_Column("Value")} = 1",
                    $"{_Column("Value")} = 2",
                    []
                )
            );
            Dialect.AddParameter(transition, "k", SqlColumnType.KeyText(64), "empty-ret");
            Convert
                .ToBoolean(await transition.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture)
                .Should()
                .BeTrue();
        }

        await transaction.CommitAsync(AbortToken);
        (await _ReadValueAsync(table, "empty-ret")).Should().Be(2);
    }

    [Fact]
    public virtual async Task should_retry_transaction_lock_deadlock_victims_in_autonomous_transactions()
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        var lockA = $"conformance.dl.a.{Guid.NewGuid():N}";
        var lockB = $"conformance.dl.b.{Guid.NewGuid():N}";
        var rendezvous = new AsyncCountdownEvent(2);
        var deadlocks = 0;

        async Task<int> runAsync(string firstLock, string secondLock)
        {
            var attempts = 0;

            return await SqlAutonomousTransaction.RunAsync(
                "conformance.lock_deadlock",
                () => Dialect.CreateConnection(ConnectionString),
                async (connection, transaction, ct) =>
                {
                    attempts++;

                    try
                    {
                        await _TakeTransactionLockAsync(connection, transaction, firstLock);

                        if (attempts == 1)
                        {
                            rendezvous.Signal();
                            await rendezvous.WaitAsync(ct).WaitAsync(_RendezvousTimeout, ct);
                        }

                        await _TakeTransactionLockAsync(connection, transaction, secondLock);
                    }
                    catch (Exception fault) when (Dialect.Classify(fault) == SqlErrorKind.Deadlock)
                    {
                        Interlocked.Increment(ref deadlocks);

                        throw;
                    }

                    return attempts;
                },
                TimeProvider.System,
                AbortToken
            );
        }

        var committedOnAttempt = await Task.WhenAll(
            Task.Run(() => runAsync(lockA, lockB), AbortToken),
            Task.Run(() => runAsync(lockB, lockA), AbortToken)
        );

        Volatile.Read(ref deadlocks).Should().BeGreaterThanOrEqualTo(1);
        committedOnAttempt.Should().Contain(1);
        committedOnAttempt.Should().Contain(a => a >= 2);
    }

    [Fact]
    public virtual async Task should_hold_every_name_one_transaction_lock_statement_takes()
    {
        var resources = Enumerable.Range(0, 3).Select(_ => $"conformance.{Guid.NewGuid():N}").ToArray();
        await using var first = await _OpenAsync();
        await using var firstTransaction = await first.BeginTransactionAsync(AbortToken);
        await _TakeTransactionLockAsync(first, firstTransaction, resources);

        // The last name, so a statement that locked only its first name would let the second holder through.
        var waiting = Task.Run(() => _TakeTransactionLockInOwnTransactionAsync(resources[^1]), AbortToken);
        // real-wait: a waiter blocked on a database lock raises no signal, so only a bounded wait shows it still waits.
        await Task.Delay(TimeSpan.FromMilliseconds(500), AbortToken);
        waiting.IsCompleted.Should().BeFalse("one statement holds every name it lists until the transaction ends");

        await firstTransaction.CommitAsync(AbortToken);
        await waiting;
    }

    [Fact]
    public virtual async Task should_step_a_change_marker_past_a_previous_marker_the_clock_has_not_passed()
    {
        // given: one marker far ahead of the database clock and one long behind it
        var table = await _CreateTableAsync();
        // Finer than any engine stores, so the step is taken from a marker the engine already cut to its precision.
        var ahead = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);
        var behind = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await _ExecuteAsync(
            $"INSERT INTO {table} ({_Column("Key")}, {_Column("Value")}, {_Column("Stamp")}) VALUES ('ahead', 1, @a), ('behind', 2, @b)",
            command =>
            {
                Dialect.AddParameter(command, "a", SqlColumnType.Timestamp, ahead);
                Dialect.AddParameter(command, "b", SqlColumnType.Timestamp, behind);
            }
        );

        // when
        async Task<DateTimeOffset> nextMarker(string key)
        {
            await using var connection = await _OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = Dialect.Render(
                new SqlClockedStatement(
                    $"SELECT {Dialect.NextChangeMarker(_Column("Stamp"))} FROM {table} WHERE {_Column("Key")} = '{key}';"
                )
            );

            return _Instant((await command.ExecuteScalarAsync(AbortToken))!);
        }

        await using var clock = await _OpenAsync();
        var stepped = await nextMarker("ahead");
        var before = await _ReadDatabaseNowAsync(clock);
        var clocked = await nextMarker("behind");
        var after = await _ReadDatabaseNowAsync(clock);

        // then: a marker the clock has not passed moves by exactly the dialect's precision; a passed one takes the clock
        var stored = _Instant(
            (
                await _ScalarObjectAsync(
                    $"SELECT {_Column("Stamp")} FROM {table} WHERE {_Column("Key")} = 'ahead'",
                    _ => { }
                )
            )!
        );
        stepped.Should().Be(stored + Dialect.TimestampPrecision);
        clocked.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
    }

    [Fact]
    public virtual async Task should_render_portable_expressions()
    {
        var table = await _CreateTableAsync();
        var stamp = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);
        await _ExecuteAsync(
            $"INSERT INTO {table} ({_Column("Key")}, {_Column("Value")}, {_Column("Flag")}, {_Column("Stamp")}, {_Column("Owner")}) VALUES ('a', 1, {Dialect.BooleanLiteral(true)}, @s, 'Hello World'), ('b', 2, {Dialect.BooleanLiteral(false)}, @s, '100% done'), ('c', 3, NULL, @s, NULL)",
            command => Dialect.AddParameter(command, "s", SqlColumnType.Timestamp, stamp)
        );

        (
            await _ScalarAsync(
                $"SELECT COUNT(*) FROM {table} WHERE {_Column("Flag")} = {Dialect.BooleanLiteral(true)}",
                _ => { }
            )
        )
            .Should()
            .Be(1L);
        (
            await _ScalarAsync(
                $"SELECT COUNT(*) FROM {table} WHERE {_Column("Flag")} = {Dialect.BooleanLiteral(false)}",
                _ => { }
            )
        )
            .Should()
            .Be(1L);

        await _ExecuteAsync($"UPDATE {table} SET {_Column("Id")} = {Dialect.NewGuid()}", _ => { });
        (await _ScalarAsync($"SELECT COUNT(DISTINCT {_Column("Id")}) FROM {table}", _ => { }))
            .Should()
            .Be(3L, "every row draws its own identifier");

        await using (var connection = await _OpenAsync())
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                $"SELECT {Dialect.ShiftBySeconds(_Column("Stamp"), _Column("Value"))} FROM {table} WHERE {_Column("Key")} = 'b'";
            (await command.ExecuteScalarAsync(AbortToken) is { } shifted ? _Instant(shifted) : default)
                .Should()
                .Be(stamp.AddSeconds(2));
        }

        (await _KeysAsync(table, Dialect.Limit("l", "o"), command =>
            {
                Dialect.AddParameter(command, "l", SqlColumnType.Int32, 1);
                Dialect.AddParameter(command, "o", SqlColumnType.Int64, 1L);
            }))
            .Should()
            .Equal("b");
        (
            await _KeysAsync(table, Dialect.Limit("l"), command =>
                Dialect.AddParameter(command, "l", SqlColumnType.Int32, 2)
            )
        )
            .Should()
            .Equal("a", "b");

        (
            await _ScalarAsync(
                $"SELECT COUNT(*) FROM {table} WHERE {Dialect.LikeIgnoringCase(_Column("Owner"), "p")}",
                command => Dialect.AddParameter(command, "p", SqlColumnType.Text(64), "%WORLD%")
            )
        )
            .Should()
            .Be(1L, "the match ignores case");
        (
            await _ScalarAsync(
                $"SELECT COUNT(*) FROM {table} WHERE {Dialect.LikeIgnoringCase(_Column("Owner"), "p")}",
                command => Dialect.AddParameter(command, "p", SqlColumnType.Text(64), "%0\\%%")
            )
        )
            .Should()
            .Be(1L, "a backslash escapes a wildcard");

        byte[] bytes = [1, 2, 3, 4];
        (
            await _ScalarObjectAsync("SELECT @b", command =>
                Dialect.AddParameter(command, "b", SqlColumnType.FixedBinary(4), bytes)
            )
        )
            .Should()
            .BeEquivalentTo(bytes);
    }

    [Fact]
    public virtual async Task should_match_ordinal_prefix_literally()
    {
        var table = await _CreateTableAsync();
        var stamp = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);
        var maxLenOwner = new string('p', 64);
        await _ExecuteAsync(
            $"INSERT INTO {table} ({_Column("Key")}, {_Column("Value")}, {_Column("Stamp")}, {_Column("Owner")}) VALUES "
                + "('k1', 1, @s, 'ws_a:u1'), "
                + "('k2', 2, @s, 'WS_A:u1'), "
                + "('k3', 3, @s, 'wsXa:u1'), "
                + "('k4', 4, @s, 'a%b[c]\\*?:1'), "
                + "('k5', 5, @s, 'aXb[c]\\*?:1'), "
                + "('k6', 6, @s, 'a%bc\\*?:1'), "
                + "('k7', 7, @s, 'prefix:ws_a:u1'), "
                + "('k8', 8, @s, NULL), "
                + "('k9', 9, @s, 'abc\\1'), "
                + "('k10', 10, @s, 'abc1'), "
                + "('k11', 11, @s, 'ws_a '), "
                + "('k12', 12, @s, 'ws_a'), "
                + "('k13', 13, @s, @maxLen), "
                + "('k14', 14, @s, @fwPercent), "
                + "('k15', 15, @s, 'ws_%:u1'), "
                + "('k16', 16, @s, @fwUnderscore), "
                + "('k17', 17, @s, 'ws__:u1'), "
                + "('k18', 18, @s, @fwBracket), "
                + "('k19', 19, @s, 'ws_[:u1'), "
                + "('k20', 20, @s, @fwBackslash), "
                + "('k21', 21, @s, 'ws_\\:u1')",
            command =>
            {
                Dialect.AddParameter(command, "s", SqlColumnType.Timestamp, stamp);
                Dialect.AddParameter(command, "maxLen", SqlColumnType.Text(64), maxLenOwner);
                Dialect.AddParameter(command, "fwPercent", SqlColumnType.Text(64), "ws_\uFF05:u1");
                Dialect.AddParameter(command, "fwUnderscore", SqlColumnType.Text(64), "ws_\uFF3F:u1");
                Dialect.AddParameter(command, "fwBracket", SqlColumnType.Text(64), "ws_\uFF3B:u1");
                Dialect.AddParameter(command, "fwBackslash", SqlColumnType.Text(64), "ws_\uFF3C:u1");
            }
        );

        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(64), "ws_a:")
            )
        )
            .Should()
            .Equal("k1");

        // Isolates '%' (k5 differs only at '%') and '[' (k6 differs only at '[').
        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(64), "a%b[c]\\*?:")
            )
        )
            .Should()
            .Equal("k4");

        // Trailing backslash must stay a literal backslash rather than escaping the trailing LIKE wildcard.
        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(64), "abc\\")
            )
        )
            .Should()
            .Equal("k9");

        // Trailing space must remain distinct under ordinal comparison.
        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(64), "ws_a ")
            )
        )
            .Should()
            .Equal("k11");

        // A prefix wider than the 64-character column must not truncate and match a 64-character row.
        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(128), new string('p', 65))
            )
        )
            .Should()
            .BeEmpty();

        // Fullwidth Unicode wildcard lookalikes must match their own code points rather than folding to ASCII wildcards.
        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(64), "ws_\uFF05:")
            )
        )
            .Should()
            .Equal("k14");

        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(64), "ws_\uFF3F:")
            )
        )
            .Should()
            .Equal("k16");

        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(64), "ws_\uFF3B:")
            )
        )
            .Should()
            .Equal("k18");

        (
            await _KeysWhereAsync(table, Dialect.StartsWithOrdinal(_Column("Owner"), "prefix"), command =>
                Dialect.AddParameter(command, "prefix", SqlColumnType.Text(64), "ws_\uFF3C:")
            )
        )
            .Should()
            .Equal("k20");
    }

    [Fact]
    public virtual async Task should_round_trip_binary_memory_whether_it_spans_its_array_or_not()
    {
        // Over 8,000 bytes, so SQL Server binds varbinary(max) rather than a sized varbinary.
        var backing = new byte[9000];
        Random.Shared.NextBytes(backing);
        ReadOnlyMemory<byte> whole = backing;
        var cases = new (string Name, ReadOnlyMemory<byte> Value)[]
        {
            ("whole array", whole),
            ("slice past the start", whole[100..]),
            ("prefix shorter than its array", whole[..100]),
            ("slice inside the array", whole[10..20]),
            ("not backed by an array", new NativeMemory(backing.AsSpan(0, 50)).Memory),
        };

        foreach (var (name, value) in cases)
        {
            var read = await _ScalarObjectAsync("SELECT @b", command =>
                Dialect.AddParameter(command, "b", SqlColumnType.Binary, value)
            );

            read.Should().BeOfType<byte[]>(name).Which.Should().Equal(value.ToArray(), name);
        }
    }

    [Fact]
    public virtual async Task should_read_without_waiting_on_a_row_another_transaction_holds()
    {
        var table = await _CreateTableAsync();
        _ = await _UpsertAsync(table, "held", increment: 1, guardBelow: null);
        await using var holder = await _OpenAsync();
        await using var transaction = await holder.BeginTransactionAsync(AbortToken);
        await using (var update = holder.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = $"UPDATE {table} SET {_Column("Value")} = {_Column("Value")} + 1";
            await update.ExecuteNonQueryAsync(AbortToken);
        }

        await using var reader = await _OpenAsync();
        await using var count = reader.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM {Dialect.ReadWithoutWaiting(table)}";
        count.CommandTimeout = 5;

        // PostgreSQL returns the row as last committed; SQL Server skips it. Neither waits for the holder.
        Convert
            .ToInt64(await count.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture)
            .Should()
            .BeInRange(0, 1);
    }

    [Fact]
    public virtual async Task should_insert_and_lock_by_a_partial_key()
    {
        var table = await _CreateTableAsync();
        await _ExecuteAsync(CreatePartialKeySql(table, Dialect.Name($"UxOwner{Guid.NewGuid():N}")), _ => { });
        var flagged = $"{_Column("Flag")} = {Dialect.BooleanLiteral(true)}";
        var insert = Dialect.Render(
            new SqlInsertIfAbsent(
                table,
                [new SqlKeyColumn(_Column("Owner"), "o")],
                [_Column("Key"), _Column("Value"), _Column("Flag")],
                ["@k", "1", Dialect.BooleanLiteral(true)],
                [_Column("Key")],
                flagged
            )
        );

        // A row with the owner but without the flag is outside the partial key, so it does not hold it.
        await _ExecuteAsync(
            $"INSERT INTO {table} ({_Column("Key")}, {_Column("Value")}, {_Column("Flag")}, {_Column("Owner")}) VALUES ('plain', 0, {Dialect.BooleanLiteral(false)}, 'owner')",
            _ => { }
        );

        (await _InsertIfAbsentAsync(insert, "first", "owner")).Should().BeTrue();
        (await _InsertIfAbsentAsync(insert, "second", "owner")).Should().BeFalse("the partial key is held");

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = Dialect.Render(
            new SqlLockedRead(table, [new SqlKeyColumn(_Column("Owner"), "o")], [_Column("Key")], flagged)
        );
        Dialect.AddParameter(read, "o", SqlColumnType.Text(64), "owner");
        var keys = new List<string>();
        await using (var reader = await read.ExecuteReaderAsync(AbortToken))
        {
            while (await reader.ReadAsync(AbortToken))
            {
                keys.Add(reader.GetString(0));
            }
        }

        keys.Should().Equal("first");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public virtual async Task should_lock_read_an_absent_filtered_key_without_waiting_on_an_uncommitted_non_key_update(
        bool lockAbsentKey
    )
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        var table = await _CreateTableAsync();
        var key = _Column("Key");
        var value = _Column("Value");
        var owner = _Column("Owner");
        var ownerNotNull = $"{owner} IS NOT NULL";
        var index = Dialect.Quote(Dialect.Name($"UxOwnerNotNull{Guid.NewGuid():N}"));
        await _ExecuteAsync($"CREATE UNIQUE INDEX {index} ON {table} ({owner}) WHERE {ownerNotNull};", _ => { });
        await _ExecuteAsync($"INSERT INTO {table} ({key}, {value}, {owner}) VALUES ('held', 1, 'stored');", _ => { });

        await using var holder = await _OpenAsync();
        await using var holderTx = await holder.BeginTransactionAsync(AbortToken);
        await using (var update = holder.CreateCommand())
        {
            update.Transaction = holderTx;
            update.CommandText = $"UPDATE {table} SET {value} = 2 WHERE {key} = 'held'";
            (await update.ExecuteNonQueryAsync(AbortToken)).Should().Be(1);
        }

        var sql = Dialect.Render(
            new SqlLockedRead(
                table,
                [new SqlKeyColumn(owner, "o")],
                [key, value],
                KeyPredicate: ownerNotNull,
                LockAbsentKey: lockAbsentKey
            )
        );

        foreach (var candidate in (string[])["absent", "z-absent"])
        {
            await using var readerConn = await _OpenAsync();
            await using var readerTx = await readerConn.BeginTransactionAsync(AbortToken);
            await using var read = readerConn.CreateCommand();
            read.Transaction = readerTx;
            read.CommandTimeout = 5;
            read.CommandText = sql;
            Dialect.AddParameter(read, "o", SqlColumnType.Text(64), candidate);

            await using var reader = await read.ExecuteReaderAsync(AbortToken);
            (await reader.ReadAsync(AbortToken)).Should().BeFalse();
        }
    }

    [Fact]
    public virtual async Task should_lock_read_an_absent_filtered_key_without_waiting_on_an_uncommitted_insert_of_another_key()
    {
        if (SerializesWriteTransactions)
        {
            return;
        }

        var table = await _CreateTableAsync();
        var key = _Column("Key");
        var value = _Column("Value");
        var owner = _Column("Owner");
        var ownerNotNull = $"{owner} IS NOT NULL";
        var index = Dialect.Quote(Dialect.Name($"UxOwnerInsert{Guid.NewGuid():N}"));
        await _ExecuteAsync($"CREATE UNIQUE INDEX {index} ON {table} ({owner}) WHERE {ownerNotNull};", _ => { });
        await _ExecuteAsync($"INSERT INTO {table} ({key}, {value}, {owner}) VALUES ('stored', 1, 'm');", _ => { });

        await using var inserter = await _OpenAsync();
        await using var insertTx = await inserter.BeginTransactionAsync(AbortToken);
        await using (var insert = inserter.CreateCommand())
        {
            insert.Transaction = insertTx;
            insert.CommandText = $"INSERT INTO {table} ({key}, {value}, {owner}) VALUES ('first', 2, 'a')";
            (await insert.ExecuteNonQueryAsync(AbortToken)).Should().Be(1);
        }

        var sql = Dialect.Render(
            new SqlLockedRead(
                table,
                [new SqlKeyColumn(owner, "o")],
                [key, value],
                KeyPredicate: ownerNotNull,
                LockAbsentKey: false
            )
        );

        foreach (var candidate in (string[])["b", "z"])
        {
            await using var readerConn = await _OpenAsync();
            await using var readerTx = await readerConn.BeginTransactionAsync(AbortToken);
            await using var read = readerConn.CreateCommand();
            read.Transaction = readerTx;
            read.CommandTimeout = 5;
            read.CommandText = sql;
            Dialect.AddParameter(read, "o", SqlColumnType.Text(64), candidate);

            await using var reader = await read.ExecuteReaderAsync(AbortToken);
            (await reader.ReadAsync(AbortToken)).Should().BeFalse();
        }
    }

    [Fact]
    public virtual async Task should_insert_each_absent_key_of_a_list_once_and_keep_the_transaction_usable()
    {
        var table = await _CreateTableAsync();
        var index = Dialect.Quote(Dialect.Name($"UxOwnerKey{Guid.NewGuid():N}"));
        await _ExecuteAsync($"CREATE UNIQUE INDEX {index} ON {table} ({_Column("Value")}, {_Column("Key")});", _ =>
        { });
        var type = SqlColumnType.KeyText(64);
        var insert = Dialect.Render(
            new SqlInsertListIfAbsent(
                table,
                [new SqlKeyColumn(_Column("Value"), "v")],
                new SqlKeyColumn(_Column("Key"), "keys"),
                type,
                new SqlKeyIndex(index, [_Column("Value"), _Column("Key")])
            )
        );

        await using (var connection = await _OpenAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync(AbortToken);

            (await insertAsync("a", "b")).Should().Be(2);
            (await insertAsync("b", "c", "c", "B", "\u0645\"'\\")).Should().Be(3, "b is stored and c repeats");
            (await insertAsync("a", "c")).Should().Be(0);
            (await insertAsync()).Should().Be(0, "an empty list has nothing to insert");

            await transaction.CommitAsync(AbortToken);

            async Task<int> insertAsync(params string[] keys)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = insert;
                Dialect.AddParameter(command, "v", SqlColumnType.Int64, 7L);
                Dialect.AddListParameter(command, "keys", type, keys);

                return await command.ExecuteNonQueryAsync(AbortToken);
            }
        }

        (await _KeysAsync(table, "", _ => { })).Should().BeEquivalentTo("a", "b", "c", "B", "\u0645\"'\\");
        (await _ReadValueAsync(table, "c")).Should().Be(7, "every row takes the shared key");
    }

    [Fact]
    public virtual async Task should_fail_loudly_once_the_engine_has_doomed_the_callers_transaction()
    {
        var table = await _CreateTableAsync();
        var insert = $"INSERT INTO {table} ({_Column("Key")}, {_Column("Value")}) VALUES ('after', 1)";
        var batches = DoomThenWriteBatches(insert);
        Exception? last = null;

        await using (var connection = await _OpenAsync())
        {
            await using var transaction = await connection.BeginTransactionAsync(AbortToken);

            foreach (var batch in batches)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = batch;

                try
                {
                    await command.ExecuteNonQueryAsync(AbortToken);
                    last = null;
                }
                // SQLite's driver refuses a statement on a transaction the engine rolled back before the engine sees
                // it, with an InvalidOperationException rather than a database error.
                catch (Exception e) when (e is DbException or InvalidOperationException)
                {
                    last = e;
                }
            }
        }

        // The write after the failure must be refused, never run in autocommit and report success.
        last.Should().NotBeNull("the write ran on a transaction the engine had already doomed");
        Dialect.Classify(last!).Should().Be(SqlErrorKind.TransactionAborted);
        (await _ReadValueAsync(table, "after")).Should().BeNull();
    }

    public virtual async Task should_retry_engine_chosen_deadlock_victims_and_apply_each_call_once()
    {
        const int pairs = 4;
        var table = await _CreateTableAsync();
        var deadlocks = 0;

        for (var pair = 0; pair < pairs; pair++)
        {
            _ = await _UpsertAsync(table, $"p{pair}-a", increment: 0, guardBelow: null);
            _ = await _UpsertAsync(table, $"p{pair}-b", increment: 0, guardBelow: null);
        }

        // Each pair locks its two rows in opposite orders and meets at a rendezvous between the two updates, so on the
        // first attempt both hold one row and wait for the other: a deadlock the engine must break by picking a victim.
        // Retries skip the rendezvous; the survivor already holds both rows, so the victim's retry only waits for it.
        var calls = Enumerable
            .Range(0, pairs)
            .SelectMany(pair =>
            {
                var rendezvous = new AsyncCountdownEvent(2);

                return new[]
                {
                    _AutonomousIncrementAsync(table, $"p{pair}-a", $"p{pair}-b", rendezvous, () =>
                        Interlocked.Increment(ref deadlocks)
                    ),
                    _AutonomousIncrementAsync(table, $"p{pair}-b", $"p{pair}-a", rendezvous, () =>
                        Interlocked.Increment(ref deadlocks)
                    ),
                };
            })
            .ToArray();

        var committedOnAttempt = await Task.WhenAll(calls);

        Volatile.Read(ref deadlocks).Should().Be(pairs, "the engine breaks each pair's deadlock with one victim");
        committedOnAttempt.Count(a => a == 1).Should().Be(pairs, "each pair's survivor commits its first attempt");
        committedOnAttempt.Count(a => a == 2).Should().Be(pairs, "each victim commits its first retry");

        for (var pair = 0; pair < pairs; pair++)
        {
            // Two calls touch each row once each; a victim's rolled-back attempt leaking into the total would make 3.
            (await _ReadValueAsync(table, $"p{pair}-a")).Should().Be(2);
            (await _ReadValueAsync(table, $"p{pair}-b")).Should().Be(2);
        }
    }

    [Fact]
    public virtual async Task should_commit_an_autonomous_call_when_a_callers_transaction_scope_rolls_back()
    {
        var table = await _CreateTableAsync();
        _ = await _UpsertAsync(table, "scope", increment: 0, guardBelow: null);

        // Qualified, because System.Transactions declares an IsolationLevel of its own.
        using (new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
        {
            // The caller works on a connection of its own, which joins the scope as it opens. An autonomous call that
            // joined beside it would turn the scope into a distributed transaction.
            await using var callers = await _OpenAsync();

            var before = await SqlAutonomousRead.RunAsync(
                "test.read",
                () => Dialect.CreateConnection(ConnectionString),
                (connection, cancellationToken) => _ReadValueAsync(connection, table, "scope", cancellationToken),
                TimeProvider.System,
                AbortToken
            );
            var written = await SqlAutonomousTransaction.RunAsync(
                "test.write",
                () => Dialect.CreateConnection(ConnectionString),
                async (connection, transaction, cancellationToken) =>
                {
                    await _IncrementAsync(connection, transaction, table, "scope", cancellationToken);

                    return true;
                },
                TimeProvider.System,
                AbortToken
            );

            before.Should().Be(0);
            written.Should().BeTrue();
        }

        (await _ReadValueAsync(table, "scope")).Should().Be(1);
    }

    public virtual async Task should_surface_the_deadlock_after_the_attempt_cap_and_apply_nothing()
    {
        var table = await _CreateTableAsync();
        _ = await _UpsertAsync(table, "cap-a", increment: 0, guardBelow: null);
        _ = await _UpsertAsync(table, "cap-b", increment: 0, guardBelow: null);
        var attempts = 0;
        var deadlocks = 0;
        var survivors = new List<Task>();

        // Every attempt meets a fresh survivor transaction that locks the rows in the opposite order and is protected
        // from being the victim, so every attempt deadlocks and the call runs out of attempts.
        var act = async () =>
            await SqlAutonomousTransaction.RunAsync(
                "test.call",
                () => Dialect.CreateConnection(ConnectionString),
                async (connection, transaction, cancellationToken) =>
                {
                    attempts++;
                    var callLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var survivorLocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    survivors.Add(_RunDeadlockSurvivorAsync(table, callLocked.Task, survivorLocked));

                    try
                    {
                        await _IncrementAsync(connection, transaction, table, "cap-a", cancellationToken);
                        callLocked.SetResult();
                        await survivorLocked.Task.WaitAsync(_RendezvousTimeout, cancellationToken);
                        await _IncrementAsync(connection, transaction, table, "cap-b", cancellationToken);

                        return attempts;
                    }
                    catch (DbException e) when (Dialect.Classify(e) == SqlErrorKind.Deadlock)
                    {
                        deadlocks++;

                        throw;
                    }
                },
                TimeProvider.System,
                AbortToken
            );

        var thrown = await act.Should().ThrowAsync<DbException>();
        await Task.WhenAll(survivors);

        Dialect
            .Classify(thrown.Which)
            .Should()
            .Be(SqlErrorKind.Deadlock, "the last attempt's fault surfaces unchanged");
        attempts.Should().Be(3, "a transient fault is retried until the attempt cap and no further");
        deadlocks.Should().Be(3, "the engine chose the call as the victim on every attempt");
        (await _ReadValueAsync(table, "cap-a")).Should().Be(3, "only the three survivors' writes committed");
        (await _ReadValueAsync(table, "cap-b")).Should().Be(3, "only the three survivors' writes committed");
    }

    private Task<int> _AutonomousIncrementAsync(
        string table,
        string firstKey,
        string secondKey,
        AsyncCountdownEvent rendezvous,
        Action onDeadlock
    )
    {
        var attempts = 0;

        return Task.Run(
            async () =>
                await SqlAutonomousTransaction.RunAsync(
                    "test.call",
                    () => Dialect.CreateConnection(ConnectionString),
                    async (connection, transaction, cancellationToken) =>
                    {
                        var attempt = ++attempts;

                        try
                        {
                            await _IncrementAsync(connection, transaction, table, firstKey, cancellationToken);

                            if (attempt == 1)
                            {
                                rendezvous.Signal();
                                await rendezvous
                                    .WaitAsync(cancellationToken)
                                    .WaitAsync(_RendezvousTimeout, cancellationToken);
                            }

                            await _IncrementAsync(connection, transaction, table, secondKey, cancellationToken);

                            return attempt;
                        }
                        catch (DbException e) when (Dialect.Classify(e) == SqlErrorKind.Deadlock)
                        {
                            onDeadlock();

                            throw;
                        }
                    },
                    TimeProvider.System,
                    AbortToken
                ),
            AbortToken
        );
    }

    private async Task _RunDeadlockSurvivorAsync(string table, Task callLocked, TaskCompletionSource survivorLocked)
    {
        // Unpooled, so the survivor's session settings never reach a pooled connection a later test reuses.
        var builder = new DbConnectionStringBuilder { ConnectionString = ConnectionString };
        builder["Pooling"] = false;

        await using var connection = Dialect.CreateConnection(builder.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);

        await using (var protect = connection.CreateCommand())
        {
            protect.Transaction = transaction;
            protect.CommandText = DeadlockSurvivorSql;
            await protect.ExecuteNonQueryAsync(AbortToken);
        }

        await _IncrementAsync(connection, transaction, table, "cap-b", AbortToken);
        survivorLocked.SetResult();
        await callLocked.WaitAsync(_RendezvousTimeout, AbortToken);

        // Waits on the call's row until the engine kills the call, then commits.
        await _IncrementAsync(connection, transaction, table, "cap-a", AbortToken);
        await transaction.CommitAsync(AbortToken);
    }

    private async Task _IncrementAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        string key,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"UPDATE {table} SET {_Column("Value")} = {_Column("Value")} + 1 WHERE {_Column("Key")} = @k";
        Dialect.AddParameter(command, "k", SqlColumnType.KeyText(64), key);

        (await command.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);
    }

    protected Task HoldAsync(DbConnection connection, DbTransaction transaction, string table, params string?[] scopes)
    {
        return SqlScopeHold.TakeAsync(
            Dialect,
            connection,
            transaction,
            table,
            [(_Column("Key"), 64)],
            _Column("Value"),
            scopes.Select(static scope => new[] { scope }),
            commandTimeoutSeconds: 15,
            AbortToken
        );
    }

    /// <summary>
    /// Holds a scope from a transaction whose snapshot is older than the scope's last hold, and returns the fault the
    /// hold ends in.
    /// </summary>
    protected async Task<Exception?> HoldFromStaleSnapshotAsync(IsolationLevel isolation, bool rowIsOlder)
    {
        var table = await _CreateTableAsync();

        if (rowIsOlder)
        {
            await holdAndCommitAsync();
        }

        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(isolation, AbortToken);

        // The first read fixes the snapshot.
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = $"SELECT COUNT(*) FROM {table}";
            await command.ExecuteScalarAsync(AbortToken);
        }

        await holdAndCommitAsync();

        try
        {
            await HoldAsync(connection, transaction, table, "scope");

            return null;
        }
        catch (DBConcurrencyException exception)
        {
            return exception;
        }
        catch (DbException exception)
        {
            return exception;
        }

        async Task holdAndCommitAsync()
        {
            await using var other = await _OpenAsync();
            await using var otherTransaction = await other.BeginTransactionAsync(AbortToken);
            await HoldAsync(other, otherTransaction, table, "scope");
            await otherTransaction.CommitAsync(AbortToken);
        }
    }

    private async Task<SqlUpserted<long>> _UpsertAsync(string table, string key, long increment, long? guardBelow)
    {
        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        var result = await _UpsertInTransactionAsync(connection, transaction, table, key, increment, guardBelow);
        await transaction.CommitAsync(AbortToken);

        return result;
    }

    private async Task<SqlUpserted<long>> _UpsertInTransactionAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        string key,
        long increment,
        long? guardBelow
    )
    {
        var value = _Column("Value");
        var statement = new SqlUpsert(
            table,
            [new SqlKeyColumn(_Column("Key"), "k")],
            [value, _Column("Stamp")],
            ["@inc", SqlDialectTokens.Now],
            $"{value} = {SqlDialectTokens.Stored}.{value} + @inc, {_Column("Stamp")} = {SqlDialectTokens.Now}",
            guardBelow is null ? null : $"{SqlDialectTokens.Stored}.{value} < @limit",
            [value]
        );

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = Dialect.Render(statement);
        Dialect.AddParameter(command, "k", SqlColumnType.KeyText(64), key);
        Dialect.AddParameter(command, "inc", SqlColumnType.Int64, increment);

        if (guardBelow is not null)
        {
            Dialect.AddParameter(command, "limit", SqlColumnType.Int64, guardBelow);
        }

        return await SqlUpsertCommand.ExecuteAsync(
            command,
            static (reader, _) => ValueTask.FromResult(reader.GetInt64(1)),
            AbortToken
        );
    }

    private async Task<bool> _InsertKeyIfAbsentAsync(
        DbConnection connection,
        DbTransaction transaction,
        string sql,
        string key
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Dialect.AddParameter(command, "k", SqlColumnType.KeyText(64), key);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        return await reader.ReadAsync(AbortToken) && reader.GetBoolean(0);
    }

    private async Task<int> _InsertKeyListAsync(
        DbConnection connection,
        DbTransaction transaction,
        string sql,
        long sharedValue,
        SqlColumnType type,
        IReadOnlyCollection<string> keys
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Dialect.AddParameter(command, "v", SqlColumnType.Int64, sharedValue);
        Dialect.AddListParameter(command, "keys", type, keys);

        return await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task<List<string>> _ClaimAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        string owner,
        int batch
    )
    {
        var statement = new SqlClaimNext(
            table,
            [_Column("Key")],
            $"{_Column("Owner")} IS NULL",
            [_Column("Key")],
            $"{_Column("Owner")} = @owner",
            [_Column("Key")],
            BatchSizeParameter: "batch"
        );

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = Dialect.Render(statement);
        Dialect.AddParameter(command, "owner", SqlColumnType.Text(64), owner);
        Dialect.AddParameter(command, "batch", SqlColumnType.Int32, batch);

        var claimed = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken))
        {
            claimed.Add(reader.GetString(0));
        }

        return claimed;
    }

    private async Task<List<string>> _ClaimInOwnTransactionAsync(string table, string owner, int batch)
    {
        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        var claimed = await _ClaimAsync(connection, transaction, table, owner, batch);
        await transaction.CommitAsync(AbortToken);

        return claimed;
    }

    private async Task<List<string>> _LockBatchAsync(
        DbConnection connection,
        DbTransaction transaction,
        string table,
        int batch
    )
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = Dialect.Render(
            new SqlLockBatch(table, [_Column("Key")], $"{_Column("Value")} >= 0", [_Column("Key")], "batch")
        );
        Dialect.AddParameter(command, "batch", SqlColumnType.Int32, batch);

        var locked = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken))
        {
            locked.Add(reader.GetString(0));
        }

        return locked;
    }

    private async Task<List<string>> _LockBatchInOwnTransactionAsync(string table, int batch)
    {
        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        var locked = await _LockBatchAsync(connection, transaction, table, batch);
        await transaction.CommitAsync(AbortToken);

        return locked;
    }

    private async Task _TakeTransactionLockAsync(
        DbConnection connection,
        DbTransaction transaction,
        params string[] resources
    )
    {
        var parameters = resources.Select((_, i) => "r" + i.ToString(CultureInfo.InvariantCulture)).ToArray();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = Dialect.Render(new SqlTransactionLock(parameters));
        for (var i = 0; i < resources.Length; i++)
        {
            Dialect.AddParameter(command, parameters[i], SqlColumnType.Text(255), resources[i]);
        }

        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task _TakeTransactionLockInOwnTransactionAsync(string resource)
    {
        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await _TakeTransactionLockAsync(connection, transaction, resource);
        await transaction.CommitAsync(AbortToken);
    }

    private async Task<bool> _InsertIfAbsentAsync(string sql, string key, string owner)
    {
        await using var connection = await _OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        Dialect.AddParameter(command, "k", SqlColumnType.KeyText(64), key);
        Dialect.AddParameter(command, "o", SqlColumnType.Text(64), owner);
        bool applied;
        await using (var reader = await command.ExecuteReaderAsync(AbortToken))
        {
            applied = await reader.ReadAsync(AbortToken) && reader.GetBoolean(0);
        }

        await transaction.CommitAsync(AbortToken);

        return applied;
    }

    private Task<List<string>> _KeysAsync(string table, string limit, Action<DbCommand> bind)
    {
        return _ReadKeysAsync($"SELECT {_Column("Key")} FROM {table} ORDER BY {_Column("Key")} {limit}", bind);
    }

    private Task<List<string>> _KeysWhereAsync(string table, string whereClause, Action<DbCommand> bind)
    {
        return _ReadKeysAsync(
            $"SELECT {_Column("Key")} FROM {table} WHERE {whereClause} ORDER BY {_Column("Key")}",
            bind
        );
    }

    private async Task<List<string>> _ReadKeysAsync(string sql, Action<DbCommand> bind)
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command);

        var keys = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken))
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    private async Task<long> _ScalarAsync(string sql, Action<DbCommand> bind)
    {
        return Convert.ToInt64(await _ScalarObjectAsync(sql, bind), CultureInfo.InvariantCulture);
    }

    private async Task<object?> _ScalarObjectAsync(string sql, Action<DbCommand> bind)
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command);

        return await command.ExecuteScalarAsync(AbortToken);
    }

    private async Task<DateTimeOffset> _ReadDatabaseNowAsync(DbConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = EngineClockSql;

        return _Instant((await command.ExecuteScalarAsync(AbortToken))!);
    }

    /// <summary>
    /// A timestamp as the driver returns it: Npgsql reads timestamptz as a UTC <see cref="DateTime" />, and SQLite stores
    /// instants as text.
    /// </summary>
    private static DateTimeOffset _Instant(object value)
    {
        return value switch
        {
            DateTimeOffset instant => instant,
            DateTime utc => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)),
            string text => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture),
            _ => throw new InvalidOperationException($"Not a timestamp: {value.GetType()}."),
        };
    }

    private async Task<long> _CountWhereInAsync<T>(
        string table,
        string column,
        SqlColumnType type,
        IReadOnlyCollection<T> values
    )
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE {Dialect.InList(_Column(column), "list", type)}";
        Dialect.AddListParameter(command, "list", type, values);

        return Convert.ToInt64(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }

    private async Task<long> _CountWhereInTuplesAsync(
        string table,
        IReadOnlyList<string> columns,
        IReadOnlyList<SqlColumnType> types,
        IReadOnlyCollection<IReadOnlyList<object>> rows
    )
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT COUNT(*) FROM {table} WHERE {Dialect.InTuples([.. columns.Select(_Column)], "rows", types)}";
        command.Parameters.AddRange(Dialect.CreateTupleListParameters("rows", types, rows).ToArray());

        return Convert.ToInt64(await command.ExecuteScalarAsync(AbortToken), CultureInfo.InvariantCulture);
    }

    [Fact]
    public virtual async Task should_store_read_and_pick_localized_text_json()
    {
        var table = await _CreateTableAsync();
        var keyCol = _Column("Key");
        var valueCol = _Column("Value");
        var payloadCol = _Column("Payload");

        var coffee = LocalizedText.Create(("ar", "قهوة"), ("en", "Coffee"));
        var tea = LocalizedText.Create(("ar-EG", "شاي"), ("en", "Tea"));
        var juice = LocalizedText.Create(("en", "Juice"));

        await using var conn = await _OpenAsync();

        foreach (
            var (k, v, payload) in new (string, long, LocalizedText?)[]
            {
                ("1", 1, coffee),
                ("2", 2, tea),
                ("3", 3, juice),
                ("4", 4, null),
            }
        )
        {
            await using var insert = conn.CreateCommand();
#pragma warning disable CA2100 // Table and column names come from the dialect's identifier quoting.
            insert.CommandText = $"INSERT INTO {table} ({keyCol}, {valueCol}, {payloadCol}) VALUES (@k, @v, @p)";
#pragma warning restore CA2100
            Dialect.AddParameter(insert, "k", SqlColumnType.KeyText(64), k);
            Dialect.AddParameter(insert, "v", SqlColumnType.Int64, v);
            Dialect.AddLocalizedTextParameter(insert, "p", payload);
            await insert.ExecuteNonQueryAsync(AbortToken);
        }

        var pickExpr = Dialect.LocalizedPick(payloadCol, "loc", "ar-EG", "en");
        await using var query = conn.CreateCommand();
#pragma warning disable CA2100 // Table, column, and pick expressions come from the dialect.
        query.CommandText = $"SELECT {keyCol}, {payloadCol}, {pickExpr} FROM {table} ORDER BY {valueCol}";
#pragma warning restore CA2100
        Dialect.AddLocalizedPickParameters(query, "loc", "ar-EG", "en");

        var rows = new List<(string Key, LocalizedText? Full, LocalizedText NonNull, string? Picked)>();
        await using var reader = await query.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken))
        {
            rows.Add(
                (
                    reader.GetString(0),
                    reader.GetLocalizedTextOrNull(1),
                    reader.GetLocalizedText(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2)
                )
            );
        }

        rows.Select(x => x.Picked).Should().Equal("قهوة", "شاي", "Juice", null);
        rows[0].Full!.Equals(coffee).Should().BeTrue();
        rows[1].Full!.Equals(tea).Should().BeTrue();
        rows[2].Full!.Equals(juice).Should().BeTrue();
        rows[3].Full.Should().BeNull();
        rows[3].NonNull.Should().BeSameAs(LocalizedText.Empty);
    }

    private static readonly System.Text.Json.JsonSerializerOptions _RelaxedJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [Fact]
    public async Task should_extract_json_text_for_keys_with_quotes_backslashes_slashes_and_control_characters()
    {
        var table = await _CreateTableAsync();
        var keyCol = _Column("Key");
        var valueCol = _Column("Value");
        var payloadCol = _Column("Payload");

        var entries = new (string Key, string Value)[]
        {
            ("a\tb", "tab"),
            ("a\nb", "newline"),
            ("a\rb", "carriage-return"),
            ("a\bb", "backspace"),
            ("a\fb", "formfeed"),
            ("a\"b", "quote"),
            ("a\\b", "backslash"),
            ("a/b", "slash"),
            ("a\\/b", "backslash-slash"),
            ("a\uFF3C\uFF0Fb", "fullwidth-backslash-slash"),
            ("a\\\uFF0Fb", "backslash-fullwidth-slash"),
            ("a\u0001b", "soh"),
        };

        var json = System.Text.Json.JsonSerializer.Serialize(
            entries.ToDictionary(static e => e.Key, static e => e.Value, StringComparer.Ordinal),
            _RelaxedJsonOptions
        );

        await using var conn = await _OpenAsync();
        await using (var insert = conn.CreateCommand())
        {
#pragma warning disable CA2100 // Table and column names come from the dialect's identifier quoting.
            insert.CommandText = $"INSERT INTO {table} ({keyCol}, {valueCol}, {payloadCol}) VALUES (@k, @v, @p)";
#pragma warning restore CA2100
            Dialect.AddParameter(insert, "k", SqlColumnType.KeyText(64), "row1");
            Dialect.AddParameter(insert, "v", SqlColumnType.Int64, 1L);
            Dialect.AddParameter(insert, "p", SqlColumnType.Json, json);
            await insert.ExecuteNonQueryAsync(AbortToken);
        }

        var expr = Dialect.JsonText(payloadCol, "jsonKey");
        var results = new Dictionary<string, object?>(StringComparer.Ordinal);

        foreach (var (jsonKey, _) in entries)
        {
            await using var query = conn.CreateCommand();
#pragma warning disable CA2100 // Table, column, and JSON expression come from the dialect.
            query.CommandText = $"SELECT {expr} FROM {table} WHERE {keyCol} = @k";
#pragma warning restore CA2100
            Dialect.AddParameter(query, "k", SqlColumnType.KeyText(64), "row1");
            Dialect.AddParameter(query, "jsonKey", SqlColumnType.Text(64), jsonKey);

            var actual = await query.ExecuteScalarAsync(AbortToken);
            results[jsonKey] = actual is DBNull ? null : actual;
        }

        results
            .Should()
            .Equal(entries.ToDictionary(static e => e.Key, static e => (object?)e.Value, StringComparer.Ordinal));

        await using (var missing = conn.CreateCommand())
        {
#pragma warning disable CA2100 // Table, column, and JSON expression come from the dialect.
            missing.CommandText = $"SELECT {expr} FROM {table} WHERE {keyCol} = @k";
#pragma warning restore CA2100
            Dialect.AddParameter(missing, "k", SqlColumnType.KeyText(64), "row1");
            Dialect.AddParameter(missing, "jsonKey", SqlColumnType.Text(64), "missing\tkey\n");

            var actual = await missing.ExecuteScalarAsync(AbortToken);
            (actual is null or DBNull).Should().BeTrue();
        }
    }

    private async Task<long?> _ReadValueAsync(string table, string key)
    {
        await using var connection = await _OpenAsync();

        return await _ReadValueAsync(connection, table, key, AbortToken);
    }

    private async Task<long?> _ReadValueAsync(
        DbConnection connection,
        string table,
        string key,
        CancellationToken cancellationToken
    )
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {_Column("Value")} FROM {table} WHERE {_Column("Key")} = @k";
        Dialect.AddParameter(command, "k", SqlColumnType.KeyText(64), key);
        var value = await command.ExecuteScalarAsync(cancellationToken);

        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private async Task _ExecuteAsync(string sql, Action<DbCommand> bind)
    {
        await using var connection = await _OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        bind(command);
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private async Task<string> _CreateTableAsync()
    {
        var schema = Dialect.Name("KitConformance");
        var name = Dialect.Name($"Items{Interlocked.Increment(ref _table)}{Guid.NewGuid():N}");
        await _ExecuteAsync(CreateTableSql(schema, name), _ => { });

        return Dialect.Qualify(schema, name);
    }

    private async Task<DbConnection> _OpenAsync()
    {
        var connection = Dialect.CreateConnection(ConnectionString);
        await connection.OpenAsync(AbortToken);

        return connection;
    }

    /// <summary>Memory whose bytes live outside any managed array, so a dialect cannot bind an array it does not have.</summary>
    private sealed class NativeMemory : MemoryManager<byte>
    {
        private readonly byte[] _bytes;

        public NativeMemory(ReadOnlySpan<byte> bytes)
        {
            _bytes = bytes.ToArray();
        }

        public override Span<byte> GetSpan() => _bytes;

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }

        // Reports no array, so MemoryMarshal.TryGetArray fails as it does for native or pooled unmanaged memory.
        protected override bool TryGetArray(out ArraySegment<byte> segment)
        {
            segment = default;

            return false;
        }
    }
}
