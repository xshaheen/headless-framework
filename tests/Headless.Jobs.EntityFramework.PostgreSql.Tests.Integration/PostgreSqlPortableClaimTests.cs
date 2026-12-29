// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the portable-claim abort hygiene conformance suite against PostgreSQL with <c>UsePortableClaims</c>.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlPortableClaimTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsPortableClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
