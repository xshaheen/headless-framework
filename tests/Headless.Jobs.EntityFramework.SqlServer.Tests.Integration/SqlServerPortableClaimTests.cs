// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the portable-claim abort hygiene conformance suite against SQL Server with <c>UsePortableClaims</c>.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerPortableClaimTests(SqlServerJobsCoordinationFixture fixture)
    : JobsPortableClaimConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
