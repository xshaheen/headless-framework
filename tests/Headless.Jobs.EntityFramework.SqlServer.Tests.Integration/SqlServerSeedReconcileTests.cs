// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the owner-scoped seed-reconcile conformance suite against SqlServer.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerSeedReconcileTests(SqlServerJobsCoordinationFixture fixture)
    : JobsSeedReconcileConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
