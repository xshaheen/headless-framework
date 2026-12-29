// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the interrupted-run conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteInterruptedRunTests(SqliteJobsCoordinationFixture fixture)
    : JobsInterruptedRunConformanceTests<SqliteJobsCoordinationFixture>(fixture);
