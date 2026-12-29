// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-paging conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteDashboardPagingTests(SqliteJobsCoordinationFixture fixture)
    : JobsDashboardPagingConformanceTests<SqliteJobsCoordinationFixture>(fixture);
