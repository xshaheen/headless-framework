// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the compensation conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCompensationTests(SqliteJobsCoordinationFixture fixture)
    : JobsCompensationConformanceTests<SqliteJobsCoordinationFixture>(fixture);
