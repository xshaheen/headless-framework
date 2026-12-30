// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerCallerTransactionScopeTests(SqlServerJobsCoordinationFixture fixture)
    : JobsCallerTransactionScopeConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
