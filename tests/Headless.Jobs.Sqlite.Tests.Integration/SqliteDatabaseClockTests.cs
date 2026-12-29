// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the database-clock conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteDatabaseClockTests(SqliteJobsCoordinationFixture fixture)
    : JobsDatabaseClockConformanceTests<SqliteJobsCoordinationFixture>(fixture);
