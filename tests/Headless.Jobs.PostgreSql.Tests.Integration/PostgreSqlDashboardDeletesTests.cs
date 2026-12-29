// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-deletes conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsReadsCollection>]
public sealed class PostgreSqlDashboardDeletesTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerDashboardDeletesConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
