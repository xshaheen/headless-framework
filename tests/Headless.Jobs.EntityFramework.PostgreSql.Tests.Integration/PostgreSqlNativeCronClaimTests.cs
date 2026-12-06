// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlNativeCronClaimTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsNativeCronClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
