// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the cron fleet-agreement conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerCronFleetAgreementTests(SqlServerJobsCoordinationFixture fixture)
    : JobsCronFleetAgreementConformanceTests<SqlServerJobsCoordinationFixture>(fixture);
