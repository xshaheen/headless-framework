// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the lease fencing conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlLeaseFencingTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsLeaseFencingConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
