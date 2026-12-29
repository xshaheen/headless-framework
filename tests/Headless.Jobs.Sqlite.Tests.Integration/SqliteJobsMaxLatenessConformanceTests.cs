// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the maximum lateness conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteJobsMaxLatenessConformanceTests(SqliteJobsCoordinationFixture fixture)
    : JobsMaxLatenessConformanceTests<SqliteJobsCoordinationFixture>(fixture);
