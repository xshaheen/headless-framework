// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the lease-renewal cost suite against PostgreSQL, counted from Npgsql's command tracing.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlLeaseRenewalCostTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsLeaseRenewalCostConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    protected override JobsRoundTripMeter CreateMeter() => new NpgsqlCommandMeter();
}
