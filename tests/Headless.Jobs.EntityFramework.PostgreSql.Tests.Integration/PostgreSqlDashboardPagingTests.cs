// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the dashboard paging conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsReadsCollection>]
public sealed class PostgreSqlDashboardPagingTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsDashboardPagingConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
