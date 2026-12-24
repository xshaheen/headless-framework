// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-reads conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerDashboardReadsTests(SqlServerJobsCoordinationFixture fixture)
    : JobsDashboardReadsConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
