// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerApplicationConfigurationTests(SqlServerJobsCoordinationFixture fixture)
    : JobsApplicationConfigurationConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
