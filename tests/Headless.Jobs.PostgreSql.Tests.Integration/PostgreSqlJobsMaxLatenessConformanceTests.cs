// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the maximum lateness conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlJobsMaxLatenessConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsMaxLatenessConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
