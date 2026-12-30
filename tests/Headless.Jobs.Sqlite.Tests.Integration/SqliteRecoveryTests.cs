// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the recovery conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteRecoveryTests(SqliteJobsCoordinationFixture fixture)
    : JobsRecoveryConformanceTests<SqliteJobsCoordinationFixture>(fixture);
