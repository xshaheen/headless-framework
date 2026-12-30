// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the enqueue-atomicity conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteEnqueueAtomicityTests(SqliteJobsCoordinationFixture fixture)
    : JobsEnqueueAtomicityConformanceTests<SqliteJobsCoordinationFixture>(fixture);
