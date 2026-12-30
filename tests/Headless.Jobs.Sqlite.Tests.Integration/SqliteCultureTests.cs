// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the culture conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCultureTests(SqliteJobsCoordinationFixture fixture)
    : JobsCultureConformanceTests<SqliteJobsCoordinationFixture>(fixture);
