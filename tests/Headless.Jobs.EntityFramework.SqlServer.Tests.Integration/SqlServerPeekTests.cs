// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the time-job peek conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerPeekTests(SqlServerJobsCoordinationFixture fixture)
    : JobsPeekConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
