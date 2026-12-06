// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard-reads conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlDashboardReadsTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsDashboardReadsConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
