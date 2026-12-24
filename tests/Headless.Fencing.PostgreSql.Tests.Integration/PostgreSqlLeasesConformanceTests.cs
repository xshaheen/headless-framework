// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlFencingFixture>]
public sealed class PostgreSqlLeasesConformanceTests(PostgreSqlFencingFixture fixture)
    : RelationalLeasesConformanceTests<PostgreSqlFencingFixture>(fixture)
{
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
