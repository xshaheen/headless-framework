// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the lease-renewal cost suite against SQL Server, counted by SqlClient's own connection statistics.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerLeaseRenewalCostTests(SqlServerJobsCoordinationFixture fixture)
    : JobsLeaseRenewalCostConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    protected override JobsRoundTripMeter CreateMeter() => new SqlClientRoundTripMeter();
}
