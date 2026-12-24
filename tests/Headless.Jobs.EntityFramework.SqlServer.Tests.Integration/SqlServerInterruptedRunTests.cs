// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the interrupted-run conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerInterruptedRunTests(SqlServerJobsCoordinationFixture fixture)
    : JobsInterruptedRunConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
