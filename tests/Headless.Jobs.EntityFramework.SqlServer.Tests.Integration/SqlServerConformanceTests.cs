// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;

namespace Tests;

/// <summary>Runs the cross-provider Jobs+Coordination conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsCoordinationConformanceTests<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>Runs the guarded time-job update conformance suite against SQL Server.</summary>
[Collection<SqlServerJobsSchedulingCollection>]
public sealed class SqlServerTimeJobUpdateTests(SqlServerJobsCoordinationFixture fixture)
    : JobsTimeJobUpdateConformanceTests<SqlServerJobsCoordinationFixture>(fixture);

/// <summary>Runs native Jobs claim conformance through SQL Server production registration.</summary>
[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerClaimConformanceTests(SqlServerJobsCoordinationFixture fixture)
    : JobsClaimConformanceTests<SqlServerJobsCoordinationFixture>(fixture)
{
    [Theory]
    [InlineData(true, "sqlserver")]
    [InlineData(false, "cas")]
    public override Task racing_claims_of_one_row_record_one_conflict_on_the_loser(
        bool useNativeClaims,
        string strategy
    ) => base.racing_claims_of_one_row_record_one_conflict_on_the_loser(useNativeClaims, strategy);
}
