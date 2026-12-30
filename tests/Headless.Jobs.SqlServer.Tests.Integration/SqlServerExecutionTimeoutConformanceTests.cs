// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the execution timeout conformance suite against SQL Server (READ COMMITTED).</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerExecutionTimeoutConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsExecutionTimeoutConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
