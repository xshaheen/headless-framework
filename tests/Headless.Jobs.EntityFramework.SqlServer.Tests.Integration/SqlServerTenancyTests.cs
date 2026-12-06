// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the Jobs tenant-propagation conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerTenancyTests(SqlServerJobsCoordinationFixture fixture)
    : JobsTenancyConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
