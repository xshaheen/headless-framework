// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the instant conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerInstantTests(SqlServerJobsCoordinationFixture fixture)
    : JobsInstantConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
