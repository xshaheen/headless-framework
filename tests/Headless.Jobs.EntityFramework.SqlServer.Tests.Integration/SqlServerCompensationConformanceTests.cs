// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the saga compensation conformance suite against SQL Server (READ COMMITTED).</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerCompensationConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsCompensationConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
