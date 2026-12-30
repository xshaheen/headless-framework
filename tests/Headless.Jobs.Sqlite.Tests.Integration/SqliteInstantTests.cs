// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the instant conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteInstantTests(SqliteJobsCoordinationFixture fixture)
    : JobsInstantConformanceTests<SqliteJobsCoordinationFixture>(fixture);
