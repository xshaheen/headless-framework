// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the run-only conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteRunOnlyTests(SqliteJobsCoordinationFixture fixture)
    : JobsRunOnlyConformanceTests<SqliteJobsCoordinationFixture>(fixture);
