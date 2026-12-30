// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cron-fleet-agreement conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteCronFleetAgreementTests(SqliteJobsCoordinationFixture fixture)
    : JobsCronFleetAgreementConformanceTests<SqliteJobsCoordinationFixture>(fixture);
