// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerStorageHealthCheckTests(SqlServerJobsCoordinationFixture fixture)
    : JobsStorageHealthCheckConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override string CheckName => "jobs-storage-sqlserver";

    protected override void UseStore(JobsOptionsBuilder jobs, string connectionString) =>
        jobs.UseSqlServer(connectionString);
}
