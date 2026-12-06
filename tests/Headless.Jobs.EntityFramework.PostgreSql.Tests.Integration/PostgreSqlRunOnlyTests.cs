// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the RunOnly claim-filter conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlRunOnlyTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsRunOnlyConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
