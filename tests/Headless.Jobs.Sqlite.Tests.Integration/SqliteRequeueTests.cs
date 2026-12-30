// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the requeue conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteRequeueTests(SqliteJobsCoordinationFixture fixture)
    : JobsRequeueConformanceTests<SqliteJobsCoordinationFixture>(fixture);
