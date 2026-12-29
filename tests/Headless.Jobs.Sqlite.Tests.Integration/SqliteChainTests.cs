// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the chain conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteChainTests(SqliteJobsCoordinationFixture fixture)
    : JobsChainConformanceTests<SqliteJobsCoordinationFixture>(fixture);
