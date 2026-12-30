// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the execution-timeout conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteExecutionTimeoutTests(SqliteJobsCoordinationFixture fixture)
    : JobsExecutionTimeoutConformanceTests<SqliteJobsCoordinationFixture>(fixture);
