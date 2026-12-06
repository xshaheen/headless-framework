// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the persisted scheduling trace context conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlTraceParentTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsTraceParentConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
