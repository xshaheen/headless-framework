// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the job-inspector conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteJobInspectorTests(SqliteJobsCoordinationFixture fixture)
    : JobInspectorConformanceTests<SqliteJobsCoordinationFixture>(fixture);
