// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the owner-scoped seed-reconcile conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlSeedReconcileTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsSeedReconcileConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
