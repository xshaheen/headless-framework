// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the signal conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteSignalTests(SqliteJobsCoordinationFixture fixture)
    : JobsSignalConformanceTests<SqliteJobsCoordinationFixture>(fixture);
