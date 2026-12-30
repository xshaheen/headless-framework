// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-deletes conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteDashboardDeletesTests(SqliteJobsCoordinationFixture fixture)
    : JobsDashboardDeletesConformanceTests<SqliteJobsCoordinationFixture>(fixture);
