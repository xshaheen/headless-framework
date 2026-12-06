// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cluster-wide concurrency conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerClusterConcurrencyTests(SqlServerJobsCoordinationFixture fixture)
    : JobsClusterConcurrencyConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
