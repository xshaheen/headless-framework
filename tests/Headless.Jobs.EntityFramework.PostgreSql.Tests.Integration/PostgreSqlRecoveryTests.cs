// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the misfire-recovery conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlRecoveryTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsRecoveryConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
