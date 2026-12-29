// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsReadsCollection>]
public sealed class PostgreSqlNativeCronClaimTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerNativeCronClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
