// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cron schedule-position advance conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsKeyedCollection>]
public sealed class SqlServerSchedulePositionTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerSchedulePositionConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
