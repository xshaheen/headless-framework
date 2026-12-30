// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsKeyedCollection>]
public sealed class PostgreSqlKeyedSchedulingTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsKeyedSchedulingConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
