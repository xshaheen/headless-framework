// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlCustomSchemaTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsCustomSchemaConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
