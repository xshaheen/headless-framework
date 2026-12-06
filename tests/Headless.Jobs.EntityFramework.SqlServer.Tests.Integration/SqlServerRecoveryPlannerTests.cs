// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the shared recovery-decision scenarios against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerRecoveryPlannerTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRecoveryPlannerConformanceTests<SqlServerJobsCoordinationFixture>(fixture, "sqlserver");
