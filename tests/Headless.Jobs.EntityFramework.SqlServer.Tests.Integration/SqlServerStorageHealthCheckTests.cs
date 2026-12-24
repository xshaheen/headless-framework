// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerStorageHealthCheckTests(SqlServerJobsCoordinationFixture fixture)
    : JobsStorageHealthCheckConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
