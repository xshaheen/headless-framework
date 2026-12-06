// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlTransactionalKeyedTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsTransactionalKeyedConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
