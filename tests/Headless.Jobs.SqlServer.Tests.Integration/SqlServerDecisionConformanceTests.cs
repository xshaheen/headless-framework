// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow decider and durable path-pruning conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerDecisionConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsDecisionConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
