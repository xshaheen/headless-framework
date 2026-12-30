// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsReadsCollection>]
public sealed class SqlServerIdempotentEnqueueTests(SqlServerJobsCoordinationFixture fixture)
    : JobsIdempotentEnqueueConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
