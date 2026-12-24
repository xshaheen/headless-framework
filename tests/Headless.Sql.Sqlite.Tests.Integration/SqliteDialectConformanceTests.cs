// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql;
using Headless.Sql.Sqlite;

namespace Tests;

public sealed class SqliteDialectConformanceTests : SqlDialectConformanceTests
{
    private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();

    protected override ISqlDialect Dialect => SqliteDialect.Instance;

    protected override string ConnectionString => _database.ConnectionString;

    protected override bool SerializesWriteTransactions => true;

    protected override string EngineClockSql => "SELECT strftime('%Y-%m-%d %H:%M:%f', 'now') || '+00:00'";

    protected override string CreateTableSql(string schema, string table)
    {
        return $"""
            CREATE TABLE {Dialect.Qualify(schema, table)} (
                key TEXT NOT NULL PRIMARY KEY,
                value INTEGER NOT NULL,
                flag INTEGER NULL,
                id TEXT NULL,
                stamp TEXT NULL,
                owner TEXT NULL,
                payload TEXT NULL
            );
            """;
    }

    protected override string CreatePartialKeySql(string table, string index)
    {
        return $"""CREATE UNIQUE INDEX "{index}" ON {table} (owner) WHERE flag = 1;""";
    }

    // A transaction begun IMMEDIATE holds the database write lock from its first statement, so two SQLite transactions
    // never hold one row each and wait on the other. The deadlock scenarios are not overridden below; throwing keeps a
    // future override from passing without ever forcing a deadlock.
    protected override string DeadlockSurvivorSql =>
        throw new NotSupportedException("SQLite serializes write transactions at begin, so it cannot deadlock.");

    // SQLite keeps a transaction alive after an ordinary error, but an OR ROLLBACK conflict (like a full disk or an I/O
    // error) rolls the whole transaction back, after which the driver refuses every statement on it.
    protected override IReadOnlyList<string> DoomThenWriteBatches(string insertAfter)
    {
        return
        [
            """
            CREATE TEMP TABLE doom (k INTEGER PRIMARY KEY);
            INSERT INTO doom VALUES (1);
            INSERT OR ROLLBACK INTO doom VALUES (1);
            """,
            insertAfter,
        ];
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _database.DisposeAsync();
        await base.DisposeAsyncCore();
    }
}
