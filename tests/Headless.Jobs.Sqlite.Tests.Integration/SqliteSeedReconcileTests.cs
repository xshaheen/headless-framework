// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the seed-reconcile conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteSeedReconcileTests(SqliteJobsCoordinationFixture fixture)
    : JobsSeedReconcileConformanceTests<SqliteJobsCoordinationFixture>(fixture);
