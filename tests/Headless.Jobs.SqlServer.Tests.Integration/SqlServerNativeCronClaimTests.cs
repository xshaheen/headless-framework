// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerNativeCronClaimTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerNativeCronClaimConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
