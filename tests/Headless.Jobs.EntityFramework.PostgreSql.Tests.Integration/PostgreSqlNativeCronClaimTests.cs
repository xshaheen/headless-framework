// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlNativeCronClaimTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsNativeCronClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
