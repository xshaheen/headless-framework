// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Sql;
using Headless.Sql.PostgreSql;
using Npgsql;
using Tests.TestSetup;

namespace Tests;

[Collection<NpgsqlTestFixture>]
public sealed class PostgreSqlDialectConformanceTests(NpgsqlTestFixture fixture) : SqlDialectConformanceTests
{
    protected override ISqlDialect Dialect => PostgreSqlDialect.Instance;

    protected override string ConnectionString => fixture.ConnectionString;

    protected override string EngineClockSql => "SELECT clock_timestamp()";

    protected override string CreateTableSql(string schema, string table)
    {
        return $"""
            CREATE SCHEMA IF NOT EXISTS "{schema}";
            CREATE TABLE "{schema}"."{table}" (
                key varchar(64) COLLATE "C" PRIMARY KEY,
                value bigint NOT NULL,
                flag boolean NULL,
                id uuid NULL,
                stamp timestamptz NULL,
                owner varchar(64) NULL,
                payload jsonb NULL
            );
            """;
    }

    protected override string CreatePartialKeySql(string table, string index)
    {
        return $"""CREATE UNIQUE INDEX "{index}" ON {table} (owner) WHERE flag = TRUE;""";
    }

    // PostgreSQL aborts whichever waiter's deadlock_timeout fires first, so a long one keeps this transaction alive.
    protected override string DeadlockSurvivorSql => "SET LOCAL deadlock_timeout = '10s'";

    // An error aborts the whole transaction; every later statement on it fails with 25P02.
    protected override IReadOnlyList<string> DoomThenWriteBatches(string insertAfter)
    {
        return ["SELECT 1 / 0", insertAfter];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_refuse_to_hold_a_scope_from_a_snapshot_older_than_its_last_hold(bool rowIsOlder)
    {
        var fault = await HoldFromStaleSnapshotAsync(IsolationLevel.RepeatableRead, rowIsOlder);

        fault
            .Should()
            .BeOfType<PostgresException>()
            .Which.SqlState.Should()
            .Be(PostgresErrorCodes.SerializationFailure);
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
}
