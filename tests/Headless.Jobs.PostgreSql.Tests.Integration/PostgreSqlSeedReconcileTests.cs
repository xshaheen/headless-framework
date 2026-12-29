// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the owner-scoped seed-reconcile conformance suite against PostgreSql.</summary>
[Collection<PostgreSqlJobsKeyedCollection>]
public sealed class PostgreSqlSeedReconcileTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerSeedReconcileConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
