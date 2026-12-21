// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the workflow decider and durable path-pruning conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlDecisionConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsDecisionConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
