// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the step-values, checkpoints, and fatal-failure conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerStepValuesConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerStepValuesConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
