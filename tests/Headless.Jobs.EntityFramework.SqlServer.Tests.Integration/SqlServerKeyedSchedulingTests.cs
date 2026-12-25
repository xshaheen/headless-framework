// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

[Collection<SqlServerJobsKeyedCollection>]
public sealed class SqlServerKeyedSchedulingTests(SqlServerJobsCoordinationFixture fixture)
    : JobsKeyedSchedulingConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override void ConfigureRetry(DbContextOptionsBuilder options) =>
        options.UseSqlServer(Fixture.ConnectionString, provider =>
            provider.EnableRetryOnFailure(1, TimeSpan.Zero, null)
        );
}
