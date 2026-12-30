// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the schedule policy scenarios against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteJobsSchedulePolicyConformanceTests(SqliteJobsCoordinationFixture fixture)
    : JobsSchedulePolicyConformanceTests<SqliteJobsCoordinationFixture>(fixture);
