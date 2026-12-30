// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlApplicationConfigurationTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsApplicationConfigurationConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
