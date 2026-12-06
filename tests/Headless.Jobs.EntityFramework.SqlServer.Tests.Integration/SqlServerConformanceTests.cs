// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>Runs the cross-provider Jobs+Coordination conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerConformanceTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsCoordinationConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture;

/// <summary>Runs native Jobs claim conformance through SQL Server production registration.</summary>
[Collection<SqlServerJobsCoordinationFixture>]
public sealed class SqlServerClaimConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : SqlServerClaimConformanceTestsBase<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>The SqlServer overrides of the shared suite, run on both the default and the retrying-strategy fixture.</summary>
public abstract class SqlServerClaimConformanceTestsBase<TFixture>(TFixture fixture)
    : JobsClaimConformanceTests<TFixture>(fixture)
    where TFixture : SqlServerJobsCoordinationFixture
{
    [Theory]
    [InlineData(true, "sqlserver")]
    [InlineData(false, "cas")]
    public override Task racing_claims_of_one_row_record_one_conflict_on_the_loser(
        bool useNativeClaims,
        string strategy
    ) => base.racing_claims_of_one_row_record_one_conflict_on_the_loser(useNativeClaims, strategy);
}
