// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Headless.Sql.SqlServer;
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
}
