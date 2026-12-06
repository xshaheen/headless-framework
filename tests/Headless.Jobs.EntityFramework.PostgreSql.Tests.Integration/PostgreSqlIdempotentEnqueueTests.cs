// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlIdempotentEnqueueTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsIdempotentEnqueueConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
