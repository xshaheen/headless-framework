// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the instant conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlInstantTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsInstantConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
