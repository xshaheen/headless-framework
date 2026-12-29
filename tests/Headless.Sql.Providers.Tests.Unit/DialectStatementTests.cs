// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Headless.Sql.PostgreSql;
using Headless.Sql.Sqlite;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Invariants every dialect's rendered statements keep, checked for both engines: the clock token is always replaced,
/// no statement catches errors, and each shape carries its engine's lock or skip-locked hint.
/// </summary>
public sealed class DialectStatementTests : TestBase
{
    public static TheoryData<string> Dialects => ["PostgreSQL", "SQL Server"];

    [Theory]
    [MemberData(nameof(Dialects))]
    public void should_replace_the_clock_token_and_never_catch_in_any_statement(string name)
    {
        var dialect = _Dialect(name);

        foreach (var sql in _Statements(dialect))
        {
            sql.Should().NotContain(SqlDialectTokens.Now);
            sql.Should().NotContain(SqlDialectTokens.Stored);
            sql.Should().NotContainEquivalentOf("TRY", "a caught error could still doom a caller's transaction");
            sql.Should().NotContainEquivalentOf("SET XACT_ABORT");
        }
    }

    [Fact]
    public void should_lock_rows_for_update_intent_and_skip_locked_rows_on_postgresql()
    {
        var dialect = PostgreSqlDialect.Instance;

        dialect.Render(_LockedRead(dialect)).Should().Contain("FOR NO KEY UPDATE");
        dialect.Render(_Claim(dialect)).Should().Contain("SKIP LOCKED");
        dialect.Render(_Delete(dialect)).Should().Contain("SKIP LOCKED");
        dialect.Render(_Insert(dialect)).Should().Contain("ON CONFLICT").And.Contain("DO NOTHING");
        dialect
            .Render(_Transition(dialect, set: "\"v\" = 1"))
            .Should()
            .Contain("clock_timestamp()")
            .And.NotContain("now()");
    }

    [Fact]
    public void should_not_hold_a_lock_after_a_plain_read()
    {
        SqlServerDialect.Instance.ReadWithoutHoldingLock("[s].[t]").Should().Be("[s].[t] WITH (READCOMMITTED)");
        PostgreSqlDialect.Instance.ReadWithoutHoldingLock("\"s\".\"t\"").Should().Be("\"s\".\"t\"");
        SqliteDialect.Instance.ReadWithoutHoldingLock("\"t\"").Should().Be("\"t\"");
    }

    [Fact]
    public void should_lock_rows_and_key_ranges_and_read_past_locks_under_any_isolation_on_sql_server()
    {
        var dialect = SqlServerDialect.Instance;

        dialect
            .Render(_LockedRead(dialect))
            .Should()
            .Contain(
                "WITH (UPDLOCK, ROWLOCK, FORCESEEK)",
                "by default only a row that exists is locked, and a seek keeps a nearly empty table from scanning"
            );
        dialect
            .Render(_LockedRead(dialect) with { LockAbsentKey = true })
            .Should()
            .Contain("WITH (UPDLOCK, HOLDLOCK, ROWLOCK, FORCESEEK)");
        dialect
            .Render(_Insert(dialect))
            .Should()
            .Contain("UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK")
            .And.Contain("sp_getapplock")
            .And.Contain("READCOMMITTEDLOCK, FORCESEEK")
            .And.NotContain("HOLDLOCK", "absent-key inserts serialize per key via sp_getapplock without range locks");
        dialect.Render(_Claim(dialect)).Should().Contain("READPAST").And.Contain("READCOMMITTEDLOCK");
        dialect.Render(_Delete(dialect)).Should().Contain("READPAST").And.Contain("READCOMMITTEDLOCK");
    }

    [Fact]
    public void should_read_the_sql_server_clock_into_a_variable_after_the_locking_read()
    {
        // SYSUTCDATETIME() inline would be evaluated when the statement starts, before its lock wait.
        var dialect = SqlServerDialect.Instance;
        var sql = dialect.Render(_LockedRead(dialect)) + dialect.Render(_Transition(dialect, set: "[v] = 1"));

        sql.IndexOf("SYSUTCDATETIME()", StringComparison.Ordinal)
            .Should()
            .BeGreaterThan(sql.IndexOf("UPDLOCK", StringComparison.Ordinal));
        sql.Should().Contain("WHERE [k] = @K AND ([v] > @now)");
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void should_evaluate_the_fence_without_writing_when_there_is_no_assignment(string name)
    {
        var dialect = _Dialect(name);

        dialect.Render(_Transition(dialect, set: null)).Should().NotContainEquivalentOf("UPDATE ");
    }

    private static IEnumerable<string> _Statements(ISqlDialect dialect)
    {
        yield return dialect.Render(_LockedRead(dialect));
        yield return dialect.Render(_Transition(dialect, set: $"{dialect.Quote("v")} = {SqlDialectTokens.Now}"));
        yield return dialect.Render(_Transition(dialect, set: null));
        yield return dialect.Render(_Insert(dialect));
        yield return dialect.Render(_InsertList(dialect, SqlColumnType.KeyText(64)));
        yield return dialect.Render(_Claim(dialect));
        yield return dialect.Render(_Delete(dialect));
        yield return dialect.Render(_Claim(dialect) with { BatchSizeParameter = "Batch" });
        yield return dialect.Render(
            _Upsert(dialect, guard: $"{SqlDialectTokens.Stored}.{dialect.Quote("v")} < @Limit")
        );
        yield return dialect.Render(_Upsert(dialect, guard: null));
        yield return dialect.Render(new SqlTransactionLock(["A", "B"]));
        yield return dialect.Render(
            new SqlClockedStatement(
                $"DELETE FROM {dialect.Qualify("s", "t")} WHERE {dialect.Quote("v")} < {SqlDialectTokens.Now}"
            )
        );
        yield return dialect.Render(
            new SqlClockedStatement(
                $"SELECT {dialect.Quote("v")} FROM {dialect.Qualify("s", "t")} WHERE {dialect.Quote("v")} < {SqlDialectTokens.Now}"
            )
            {
                ReadsOneRow = true,
            }
        );
    }

    [Fact]
    public void should_read_the_clock_inline_only_for_a_one_row_read_that_names_it_once_on_postgresql()
    {
        var dialect = PostgreSqlDialect.Instance;
        var read =
            $"SELECT CASE WHEN \"v\" > {SqlDialectTokens.Now} THEN 1 ELSE 0 END FROM \"s\".\"t\" WHERE \"k\" = @k;";
        var twice =
            $"SELECT {SqlDialectTokens.Now}, CASE WHEN \"v\" > {SqlDialectTokens.Now} THEN 1 ELSE 0 END FROM \"s\".\"t\";";

        dialect
            .Render(new SqlClockedStatement(read) { ReadsOneRow = true })
            .Should()
            .Be("SELECT CASE WHEN \"v\" > clock_timestamp() THEN 1 ELSE 0 END FROM \"s\".\"t\" WHERE \"k\" = @k;");
        dialect
            .Render(new SqlClockedStatement(read))
            .Should()
            .StartWith(
                "WITH clock AS MATERIALIZED",
                "a statement that may touch several rows keeps one instant for all"
            );
        dialect
            .Render(new SqlClockedStatement(twice) { ReadsOneRow = true })
            .Should()
            .StartWith("WITH clock AS MATERIALIZED", "two inline calls would each read their own instant");
    }

    [Fact]
    public void should_upsert_with_on_conflict_and_bound_claims_by_the_batch_parameter_on_postgresql()
    {
        var dialect = PostgreSqlDialect.Instance;

        dialect.Render(_Upsert(dialect, guard: "stored.\"v\" < 1")).Should().Contain("ON CONFLICT (\"k\") DO UPDATE");
        dialect.Render(_Claim(dialect) with { BatchSizeParameter = "Batch" }).Should().Contain("LIMIT @Batch");
        dialect.Render(_Claim(dialect)).Should().Contain("LIMIT 1");
    }

    [Fact]
    public void should_lock_the_key_before_reading_the_clock_in_an_upsert_on_sql_server()
    {
        var dialect = SqlServerDialect.Instance;
        var sql = dialect.Render(_Upsert(dialect, guard: null));

        sql.Should()
            .NotContain("HOLDLOCK", "absent-key upserts serialize per key via sp_getapplock without range locks");
        sql.Should().Contain("sp_getapplock");
        sql.IndexOf("SYSUTCDATETIME()", StringComparison.Ordinal)
            .Should()
            .BeGreaterThan(sql.IndexOf("UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK", StringComparison.Ordinal));
        sql.LastIndexOf("SYSUTCDATETIME()", StringComparison.Ordinal)
            .Should()
            .BeGreaterThan(sql.IndexOf("sp_getapplock", StringComparison.Ordinal));
        dialect.Render(_Claim(dialect) with { BatchSizeParameter = "Batch" }).Should().Contain("TOP (@Batch)");
    }

    [Fact]
    public void should_compare_with_a_list_through_any_on_postgresql_and_typed_openjson_on_sql_server()
    {
        PostgreSqlDialect.Instance.InList("\"k\"", "Keys", SqlColumnType.KeyText(64)).Should().Be("\"k\" = ANY(@Keys)");
        SqlServerDialect
            .Instance.InList("[k]", "Keys", SqlColumnType.KeyText(64))
            .Should()
            .Be("[k] IN (SELECT [value] FROM OPENJSON(@Keys) WITH ([value] nvarchar(64) '$'))");
        SqlServerDialect.Instance.InList("[k]", "Ids", SqlColumnType.Guid).Should().Contain("uniqueidentifier");
        SqlServerDialect.Instance.InList("[k]", "Texts", SqlColumnType.Text(0)).Should().Contain("nvarchar(max)");
    }

    [Fact]
    public void should_take_each_transaction_lock_in_list_order_in_one_batch()
    {
        var statement = new SqlTransactionLock(["A", "B"]);

        PostgreSqlDialect
            .Instance.Render(statement)
            .Should()
            .Be(
                "SELECT pg_advisory_xact_lock(hashtextextended(@A, 0));\nSELECT pg_advisory_xact_lock(hashtextextended(@B, 0));"
            );

        var sqlServer = SqlServerDialect.Instance.Render(statement);
        sqlServer.Should().StartWith("DECLARE @lockResult int,").And.Contain("@Resource = @A");
        sqlServer
            .IndexOf("@Resource = @A", StringComparison.Ordinal)
            .Should()
            .BeLessThan(sqlServer.IndexOf("@Resource = @B", StringComparison.Ordinal));
        sqlServer.Split("DECLARE").Should().HaveCount(2, "a batch declares the result variable once");
        sqlServer.Split("THROW").Should().HaveCount(3, "every refused lock ends the batch");
        sqlServer.Should().Contain("WHEN -3 THEN 51003");
        sqlServer.Should().Contain("WHEN -1 THEN 51001");
        sqlServer.Should().Contain("WHEN -2 THEN 51002");
    }

    [Fact]
    public void should_render_valid_returning_clause_on_postgresql_when_returning_is_empty()
    {
        var dialect = PostgreSqlDialect.Instance;
        var transition = new SqlFencedTransition(
            dialect.Qualify("s", "t"),
            [new(dialect.Quote("k"), "K")],
            "\"v\" > 0",
            "\"v\" = 1",
            []
        );
        var insert = new SqlInsertIfAbsent(
            dialect.Qualify("s", "t"),
            [new(dialect.Quote("k"), "K")],
            ["\"v\""],
            ["1"],
            []
        );

        dialect.Render(transition).Should().Contain("RETURNING 1");
        dialect.Render(insert).Should().Contain("RETURNING 1");
    }

    [Fact]
    public void should_seek_and_lock_only_the_listed_keys_when_inserting_a_list_on_sql_server()
    {
        var dialect = SqlServerDialect.Instance;

        dialect
            .Render(_InsertList(dialect, SqlColumnType.KeyText(64)))
            .Should()
            .Contain("UPDLOCK, ROWLOCK, REPEATABLEREAD, FORCESEEK([PK_t]([p], [k]))")
            .And.Contain("sp_getapplock")
            .And.NotContain("HOLDLOCK", "list inserts serialize per shared key via sp_getapplock without range locks")
            .And.Contain("SELECT DISTINCT [value] COLLATE Latin1_General_100_BIN2");
        dialect
            .Render(_InsertList(dialect, SqlColumnType.Int64))
            .Should()
            .NotContain("COLLATE", "only text has a collation");
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void should_refuse_to_insert_a_binary_or_json_list(string name)
    {
        var dialect = _Dialect(name);

        foreach (var type in new[] { SqlColumnType.Binary, SqlColumnType.Json })
        {
            var act = () => dialect.Render(_InsertList(dialect, type));

            act.Should().Throw<ArgumentException>();
        }
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void should_refuse_a_transaction_lock_without_a_name(string name)
    {
        var dialect = _Dialect(name);

        var act = () => dialect.Render(new SqlTransactionLock([]));

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [MemberData(nameof(Dialects))]
    public void should_refuse_a_binary_list(string name)
    {
        var dialect = _Dialect(name);

        var act = () => dialect.InList("x", "Values", SqlColumnType.Binary);

        act.Should().Throw<ArgumentException>();
    }

    private static SqlUpsert _Upsert(ISqlDialect d, string? guard) =>
        new(
            d.Qualify("s", "t"),
            [new(d.Quote("k"), "K")],
            [d.Quote("v")],
            [SqlDialectTokens.Now],
            $"{d.Quote("v")} = {SqlDialectTokens.Stored}.{d.Quote("v")} + 1",
            guard,
            [d.Quote("v")]
        );

    private static SqlLockedRead _LockedRead(ISqlDialect d) =>
        new(d.Qualify("s", "t"), [new(d.Quote("k"), "K")], [d.Quote("v")]);

    private static SqlFencedTransition _Transition(ISqlDialect d, string? set) =>
        new(
            d.Qualify("s", "t"),
            [new(d.Quote("k"), "K")],
            $"{d.Quote("v")} > {SqlDialectTokens.Now}",
            set,
            [d.Quote("v")]
        );

    private static SqlInsertIfAbsent _Insert(ISqlDialect d) =>
        new(d.Qualify("s", "t"), [new(d.Quote("k"), "K")], [d.Quote("v")], [SqlDialectTokens.Now], [d.Quote("v")]);

    private static SqlInsertListIfAbsent _InsertList(ISqlDialect d, SqlColumnType type) =>
        new(
            d.Qualify("s", "t"),
            [new(d.Quote("p"), "P")],
            new(d.Quote("k"), "Keys"),
            type,
            new(d.Quote("PK_t"), [d.Quote("p"), d.Quote("k")])
        );

    [Fact]
    public void should_seek_a_claim_on_sql_server_alone_and_keep_its_lock_hints()
    {
        var sqlServer = SqlServerDialect.Instance;
        var postgreSql = PostgreSqlDialect.Instance;

        sqlServer
            .Render(_Claim(sqlServer) with { Seek = true })
            .Should()
            .Be(
                sqlServer
                    .Render(_Claim(sqlServer))
                    .Replace("WITH (UPDLOCK", "WITH (FORCESEEK, UPDLOCK", StringComparison.Ordinal)
            )
            .And.Contain("WITH (FORCESEEK, UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)");
        sqlServer.Render(_Claim(sqlServer)).Should().NotContain("FORCESEEK");
        postgreSql
            .Render(_Claim(postgreSql) with { Seek = true })
            .Should()
            .Be(postgreSql.Render(_Claim(postgreSql)), "PostgreSQL has no such hint and must run the same text");
    }

    [Fact]
    public void should_seek_delete_and_lock_batches_on_sql_server_alone_and_keep_their_lock_hints()
    {
        var sqlServer = SqlServerDialect.Instance;
        var postgreSql = PostgreSqlDialect.Instance;
        var sqlite = SqliteDialect.Instance;

        sqlServer
            .Render(_Delete(sqlServer) with { Seek = true })
            .Should()
            .Be(
                sqlServer
                    .Render(_Delete(sqlServer))
                    .Replace("WITH (UPDLOCK", "WITH (FORCESEEK, UPDLOCK", StringComparison.Ordinal)
            )
            .And.Contain("WITH (FORCESEEK, UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)");
        sqlServer.Render(_Delete(sqlServer)).Should().NotContain("FORCESEEK");
        postgreSql.Render(_Delete(postgreSql) with { Seek = true }).Should().Be(postgreSql.Render(_Delete(postgreSql)));
        sqlite.Render(_Delete(sqlite) with { Seek = true }).Should().Be(sqlite.Render(_Delete(sqlite)));

        sqlServer
            .Render(_LockBatch(sqlServer) with { Seek = true })
            .Should()
            .Be(
                sqlServer
                    .Render(_LockBatch(sqlServer))
                    .Replace("WITH (UPDLOCK", "WITH (FORCESEEK, UPDLOCK", StringComparison.Ordinal)
            )
            .And.Contain("WITH (FORCESEEK, UPDLOCK, READPAST, ROWLOCK, READCOMMITTEDLOCK)");
        sqlServer.Render(_LockBatch(sqlServer)).Should().NotContain("FORCESEEK");
        postgreSql
            .Render(_LockBatch(postgreSql) with { Seek = true })
            .Should()
            .Be(postgreSql.Render(_LockBatch(postgreSql)));
        sqlite.Render(_LockBatch(sqlite) with { Seek = true }).Should().Be(sqlite.Render(_LockBatch(sqlite)));
    }

    private static SqlLockBatch _LockBatch(ISqlDialect d) =>
        new(
            d.Qualify("s", "t"),
            [d.Quote("k")],
            $"{d.Quote("v")} <= {SqlDialectTokens.Now}",
            [d.Quote("k")],
            "BatchSize"
        );

    private static SqlClaimNext _Claim(ISqlDialect d) =>
        new(
            d.Qualify("s", "t"),
            [d.Quote("k")],
            $"{d.Quote("v")} <= {SqlDialectTokens.Now}",
            [d.Quote("v")],
            $"{d.Quote("v")} = {SqlDialectTokens.Now}",
            [d.Quote("k")]
        );

    private static SqlDeleteBatch _Delete(ISqlDialect d) =>
        new(
            d.Qualify("s", "t"),
            [d.Quote("k")],
            $"{d.Quote("v")} <= {d.ShiftByDuration(SqlDialectTokens.Now, "Age", subtract: true)}",
            "BatchSize"
        );

    private static ISqlDialect _Dialect(string name) =>
        string.Equals(name, "PostgreSQL", StringComparison.Ordinal)
            ? PostgreSqlDialect.Instance
            : SqlServerDialect.Instance;
}
