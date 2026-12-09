// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>
/// The conformance scenarios that claim or purge with <c>READPAST</c>, re-run on a lease database with read committed
/// snapshot isolation on, where <c>READPAST</c> at READ COMMITTED is refused unless the provider adds
/// <c>READCOMMITTEDLOCK</c>.
/// </summary>
[Collection<SqlServerRcsiFencingFixture>]
public sealed class SqlServerRcsiLeasesConformanceTests(SqlServerRcsiFencingFixture fixture)
    : RelationalLeasesConformanceTests<SqlServerRcsiFencingFixture>(fixture)
{
    [Fact]
    public async Task should_run_against_a_lease_database_with_read_committed_snapshot_on()
    {
        (
            await Fixture.ScalarAsync(
                "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE database_id = DB_ID()",
                AbortToken
            )
        )
            .Should()
            .Be(1);
    }

    [Fact]
    public override Task should_skip_a_lease_another_unit_claimed_when_claiming_inside_a_unit()
    {
        return base.should_skip_a_lease_another_unit_claimed_when_claiming_inside_a_unit();
    }

    [Fact]
    public override Task should_read_the_status_without_waiting_on_an_uncommitted_write_to_the_lease()
    {
        return base.should_read_the_status_without_waiting_on_an_uncommitted_write_to_the_lease();
    }
}
