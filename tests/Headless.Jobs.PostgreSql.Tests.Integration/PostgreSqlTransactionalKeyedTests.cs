// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsKeyedCollection>]
public sealed class PostgreSqlTransactionalKeyedTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsTransactionalKeyedConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
