// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the overlap conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteOverlapTests(SqliteJobsCoordinationFixture fixture)
    : JobsOverlapConformanceTests<SqliteJobsCoordinationFixture>(fixture);
