// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerNativeCronClaimTests(SqlServerJobsCoordinationFixture fixture)
    : JobsNativeCronClaimConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
