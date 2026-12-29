// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the step-values, checkpoints, and fatal-failure conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlStepValuesConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerStepValuesConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
