// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cron materialization conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCronMaterializationTests(SqliteJobsCoordinationFixture fixture)
    : JobsCronMaterializationConformanceTests<SqliteJobsCoordinationFixture>(fixture);
