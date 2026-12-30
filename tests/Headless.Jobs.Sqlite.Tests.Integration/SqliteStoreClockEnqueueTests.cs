// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the store-clock-enqueue conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteStoreClockEnqueueTests(SqliteJobsCoordinationFixture fixture)
    : JobsStoreClockEnqueueConformanceTests<SqliteJobsCoordinationFixture>(fixture);
