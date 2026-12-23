// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlGenericCronClaimTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsGenericCronClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
