// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the schedule policy scenarios against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlJobsSchedulePolicyConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsSchedulePolicyConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
