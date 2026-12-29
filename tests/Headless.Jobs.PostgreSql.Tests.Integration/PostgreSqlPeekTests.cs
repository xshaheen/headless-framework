// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the time-job peek conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsReadsCollection>]
public sealed class PostgreSqlPeekTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerPeekConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
