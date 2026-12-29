// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the server claim conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerServerClaimConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerClaimConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
