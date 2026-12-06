// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the shared recovery-decision scenarios against PostgreSQL.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlRecoveryPlannerTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsRecoveryPlannerConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture, "postgresql");
