// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-deletes conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerDashboardDeletesTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerDashboardDeletesConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
