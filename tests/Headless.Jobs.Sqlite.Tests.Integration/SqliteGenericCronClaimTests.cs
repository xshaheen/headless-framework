// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the generic-cron-claim conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteGenericCronClaimTests(SqliteJobsCoordinationFixture fixture)
    : JobsGenericCronClaimConformanceTests<SqliteJobsCoordinationFixture>(fixture);
