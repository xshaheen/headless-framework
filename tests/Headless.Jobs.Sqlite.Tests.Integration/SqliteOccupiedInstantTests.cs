// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the occupied-instant conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteOccupiedInstantTests(SqliteJobsCoordinationFixture fixture)
    : JobsOccupiedInstantConformanceTests<SqliteJobsCoordinationFixture>(fixture);
