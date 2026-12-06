// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cluster-wide concurrency conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlClusterConcurrencyTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsClusterConcurrencyConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
