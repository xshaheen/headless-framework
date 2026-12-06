// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard paging conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerDashboardPagingTests(SqlServerJobsCoordinationFixture fixture)
    : JobsDashboardPagingConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
