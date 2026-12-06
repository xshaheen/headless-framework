// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the time-job peek conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlPeekTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsPeekConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
