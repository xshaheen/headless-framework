// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the schedule-position conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteSchedulePositionTests(SqliteJobsCoordinationFixture fixture)
    : JobsSchedulePositionConformanceTests<SqliteJobsCoordinationFixture>(fixture);
