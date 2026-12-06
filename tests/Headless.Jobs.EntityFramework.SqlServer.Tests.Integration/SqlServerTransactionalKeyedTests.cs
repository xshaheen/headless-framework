// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerTransactionalKeyedTests(SqlServerJobsCoordinationFixture fixture)
    : JobsTransactionalKeyedConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
