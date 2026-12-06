// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerIdempotentEnqueueTests(SqlServerJobsCoordinationFixture fixture)
    : JobsIdempotentEnqueueConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
