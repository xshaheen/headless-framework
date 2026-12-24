// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the in-process retry conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlInProcessRetryTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsInProcessRetryConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
