// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the attempt-history conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteAttemptHistoryTests(SqliteJobsCoordinationFixture fixture)
    : JobsAttemptHistoryConformanceTests<SqliteJobsCoordinationFixture>(fixture);
