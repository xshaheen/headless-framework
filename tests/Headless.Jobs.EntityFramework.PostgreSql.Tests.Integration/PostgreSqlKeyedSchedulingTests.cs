// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlKeyedSchedulingTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsKeyedSchedulingConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    protected override void ConfigureRetry(DbContextOptionsBuilder options) =>
        options.UseNpgsql(Fixture.ConnectionString, provider => provider.EnableRetryOnFailure(1, TimeSpan.Zero, null));
}
