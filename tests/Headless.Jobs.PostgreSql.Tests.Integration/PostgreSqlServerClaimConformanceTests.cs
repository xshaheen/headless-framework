// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the server claim conformance suite against PostgreSQL.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlServerClaimConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
