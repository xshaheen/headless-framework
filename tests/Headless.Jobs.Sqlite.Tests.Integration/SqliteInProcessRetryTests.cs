// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the in-process-retry conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteInProcessRetryTests(SqliteJobsCoordinationFixture fixture)
    : JobsInProcessRetryConformanceTests<SqliteJobsCoordinationFixture>(fixture);
