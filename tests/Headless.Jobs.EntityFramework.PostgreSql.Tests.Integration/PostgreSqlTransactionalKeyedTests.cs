// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlTransactionalKeyedTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsTransactionalKeyedConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
