// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the trace-parent conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteTraceParentTests(SqliteJobsCoordinationFixture fixture)
    : JobsTraceParentConformanceTests<SqliteJobsCoordinationFixture>(fixture);
