// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the schedule policy scenarios against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerJobsSchedulePolicyConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsSchedulePolicyConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
