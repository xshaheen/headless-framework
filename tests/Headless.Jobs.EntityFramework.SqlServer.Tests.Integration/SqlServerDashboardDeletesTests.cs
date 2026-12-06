// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-deletes conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerDashboardDeletesTests(SqlServerJobsCoordinationFixture fixture)
    : JobsDashboardDeletesConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
