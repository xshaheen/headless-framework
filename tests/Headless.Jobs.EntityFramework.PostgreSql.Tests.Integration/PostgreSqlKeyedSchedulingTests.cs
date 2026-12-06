// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlKeyedSchedulingTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsKeyedSchedulingConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    protected override void ConfigureRetry(DbContextOptionsBuilder options) =>
        options.UseNpgsql(Fixture.ConnectionString, provider => provider.EnableRetryOnFailure(1, TimeSpan.Zero, null));
}
