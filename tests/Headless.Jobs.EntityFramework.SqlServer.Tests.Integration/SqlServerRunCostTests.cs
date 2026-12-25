// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the job-run cost suite against SQL Server, counted by SqlClient's own connection statistics.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerRunCostTests(SqlServerJobsCoordinationFixture fixture)
    : JobsRunCostConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override JobsRoundTripMeter CreateMeter() => new SqlClientRoundTripMeter();
}
