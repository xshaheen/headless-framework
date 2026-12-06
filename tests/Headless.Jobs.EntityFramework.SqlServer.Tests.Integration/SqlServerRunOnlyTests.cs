// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the RunOnly claim-filter conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerRunOnlyTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRunOnlyConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
