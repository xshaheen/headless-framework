// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the shared recovery-decision scenarios against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteRecoveryPlannerTests(SqliteJobsCoordinationFixture fixture)
    : JobsRecoveryPlannerConformanceTests<SqliteJobsCoordinationFixture>(fixture, "sqlite");
