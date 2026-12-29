// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>Runs the Jobs claim conformance suite against SQLite.</summary>
[Collection<SqliteJobsCoordinationFixture>]
public sealed class SqliteClaimTests(SqliteJobsCoordinationFixture fixture)
    : JobsClaimConformanceTests<SqliteJobsCoordinationFixture>(fixture)
{
    [Theory]
    [InlineData("sqlite")]
    public override Task racing_claims_of_one_row_record_one_conflict_on_the_loser(string strategy) =>
        base.racing_claims_of_one_row_record_one_conflict_on_the_loser(strategy);
}
