// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the persisted scheduling trace context conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerTraceParentTests(SqlServerJobsCoordinationFixture fixture)
    : JobsTraceParentConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
