// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the owner-scoped seed-reconcile conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsKeyedCollection>]
public sealed class SqlServerSeedReconcileTests(SqlServerJobsCoordinationFixture fixture)
    : JobsServerSeedReconcileConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
