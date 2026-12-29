// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the retention conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteRetentionTests(SqliteJobsCoordinationFixture fixture)
    : JobsRetentionConformanceTests<SqliteJobsCoordinationFixture>(fixture);
