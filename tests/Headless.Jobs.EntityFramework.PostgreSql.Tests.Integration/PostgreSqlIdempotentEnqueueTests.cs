// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsReadsCollection>]
public sealed class PostgreSqlIdempotentEnqueueTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsIdempotentEnqueueConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
