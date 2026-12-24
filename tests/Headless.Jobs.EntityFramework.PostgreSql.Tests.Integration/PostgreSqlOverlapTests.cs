// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cron overlap-policy conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlOverlapTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsOverlapConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
