// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Microsoft.Data.Sqlite;

namespace Tests;

[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteStorageHealthCheckTests(SqliteJobsCoordinationFixture fixture)
    : JobsStorageHealthCheckConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
    protected override string CheckName => "jobs-storage-sqlite";

    protected override void UseStore(JobsOptionsBuilder jobs, string connectionString) =>
        jobs.UseSqlite(connectionString);

    // SQLite creates a missing database file, so only a path whose directory does not exist cannot be opened.
    protected override string MissingDatabaseConnectionString() =>
        new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "jobs.db"),
        }.ConnectionString;
}
