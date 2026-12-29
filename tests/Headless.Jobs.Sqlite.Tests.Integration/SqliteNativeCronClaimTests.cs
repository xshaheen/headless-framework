// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the native-cron-claim conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteNativeCronClaimTests(SqliteJobsCoordinationFixture fixture)
    : JobsNativeCronClaimConformanceTests<SqliteJobsCoordinationFixture>(fixture);
