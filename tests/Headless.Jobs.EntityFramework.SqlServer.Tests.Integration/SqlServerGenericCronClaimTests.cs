// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerGenericCronClaimTests(SqlServerJobsCoordinationFixture fixture)
    : JobsGenericCronClaimConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
