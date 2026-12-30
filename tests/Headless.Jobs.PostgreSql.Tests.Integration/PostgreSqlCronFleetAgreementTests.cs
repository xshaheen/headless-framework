// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the two-node cron fleet agreement scenarios against PostgreSQL.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlCronFleetAgreementTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsCronFleetAgreementConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);
