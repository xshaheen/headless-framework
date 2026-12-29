// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the interrupted-run conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlInterruptedRunTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsInterruptedRunConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
