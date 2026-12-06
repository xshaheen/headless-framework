// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cluster-wide concurrency conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlClusterConcurrencyTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsClusterConcurrencyConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
