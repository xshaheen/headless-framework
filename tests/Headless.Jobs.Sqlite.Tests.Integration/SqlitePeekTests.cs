// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the peek conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqlitePeekTests(SqliteJobsCoordinationFixture fixture)
    : JobsPeekConformanceTests<SqliteJobsCoordinationFixture>(fixture);
