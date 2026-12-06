// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-deletes conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlDashboardDeletesTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsDashboardDeletesConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
