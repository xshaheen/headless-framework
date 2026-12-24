// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the execution timeout conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlExecutionTimeoutConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsExecutionTimeoutConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
