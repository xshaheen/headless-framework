// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the forward workflow retry conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlWorkflowRetryConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerWorkflowRetryConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
