// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerTransactionalKeyedTests(SqlServerJobsCoordinationFixture fixture)
    : JobsTransactionalKeyedConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
