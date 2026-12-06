// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cron schedule-position advance conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerSchedulePositionTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerSchedulePositionTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerSchedulePositionTestsBase<TFixture>(TFixture fixture)
    : JobsSchedulePositionConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;
