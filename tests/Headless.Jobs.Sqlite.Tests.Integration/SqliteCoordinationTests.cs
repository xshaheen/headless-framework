// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the coordination conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCoordinationTests(SqliteJobsCoordinationFixture fixture)
    : JobsCoordinationConformanceTests<SqliteJobsCoordinationFixture>(fixture);
