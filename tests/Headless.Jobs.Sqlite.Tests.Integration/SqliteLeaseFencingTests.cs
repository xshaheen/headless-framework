// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the lease-fencing conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteLeaseFencingTests(SqliteJobsCoordinationFixture fixture)
    : JobsLeaseFencingConformanceTests<SqliteJobsCoordinationFixture>(fixture);
