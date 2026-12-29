// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlCallerTransactionScopeTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsCallerTransactionScopeConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
