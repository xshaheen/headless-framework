// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>Runs the cross-provider Jobs+Coordination conformance suite against Postgres.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsServerCoordinationConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>Runs the guarded time-job update conformance suite against Postgres.</summary>
[Collection<PostgreSqlJobsSchedulingCollection>]
public sealed class PostgreSqlTimeJobUpdateTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsTimeJobUpdateConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>Runs native Jobs claim conformance through PostgreSQL production registration.</summary>
[Collection<PostgreSqlJobsClaimsCollection>]
public sealed class PostgreSqlClaimConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsClaimConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    [Theory]
    [InlineData("postgresql")]
    public override Task racing_claims_of_one_row_record_one_conflict_on_the_loser(string strategy) =>
        base.racing_claims_of_one_row_record_one_conflict_on_the_loser(strategy);
}
