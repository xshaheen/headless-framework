// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the job-run cost suite against PostgreSQL, counted from Npgsql's command tracing.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlRunCostTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsRunCostConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    protected override JobsRoundTripMeter CreateMeter() => new NpgsqlCommandMeter();
}
