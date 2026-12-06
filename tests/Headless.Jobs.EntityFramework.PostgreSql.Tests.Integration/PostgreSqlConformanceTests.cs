// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>Runs the cross-provider Jobs+Coordination conformance suite against Postgres.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : PostgreSqlConformanceTestsBase<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>The PostgreSql overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class PostgreSqlConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsCoordinationConformanceTests<TFixture>(fixture)
    where TFixture : PostgreSqlJobsCoordinationFixture;

/// <summary>Runs native Jobs claim conformance through PostgreSQL production registration.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlClaimConformanceTests(PostgreSqlJobsCoordinationFixture fixture)
    : PostgreSqlClaimConformanceTestsBase<PostgreSqlJobsCoordinationFixture>(fixture);

/// <summary>The PostgreSql overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class PostgreSqlClaimConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsClaimConformanceTests<TFixture>(fixture)
    where TFixture : PostgreSqlJobsCoordinationFixture
{
    [Theory]
    [InlineData(true, "postgresql")]
    [InlineData(false, "cas")]
    public override Task racing_claims_of_one_row_record_one_conflict_on_the_loser(
        bool useNativeClaims,
        string strategy
    ) => base.racing_claims_of_one_row_record_one_conflict_on_the_loser(useNativeClaims, strategy);
}
