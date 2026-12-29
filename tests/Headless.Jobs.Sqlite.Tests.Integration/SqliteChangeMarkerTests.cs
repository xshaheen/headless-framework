// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the change-marker conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteChangeMarkerTests(SqliteJobsCoordinationFixture fixture)
    : JobsChangeMarkerConformanceTests<SqliteJobsCoordinationFixture>(fixture);
