// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the progress conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteProgressTests(SqliteJobsCoordinationFixture fixture)
    : JobsProgressConformanceTests<SqliteJobsCoordinationFixture>(fixture);
