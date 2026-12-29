// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the retry-delay conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteRetryDelayTests(SqliteJobsCoordinationFixture fixture)
    : JobsRetryDelayConformanceTests<SqliteJobsCoordinationFixture>(fixture);
