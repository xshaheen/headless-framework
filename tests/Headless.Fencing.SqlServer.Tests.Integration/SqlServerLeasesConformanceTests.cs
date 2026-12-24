// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerFencingFixture>]
public sealed class SqlServerLeasesConformanceTests(SqlServerFencingFixture fixture)
    : RelationalLeasesConformanceTests<SqlServerFencingFixture>(fixture)
{
    [Fact]
    public override Task should_skip_a_lease_another_unit_claimed_when_claiming_inside_a_unit()
    {
        return base.should_skip_a_lease_another_unit_claimed_when_claiming_inside_a_unit();
    }
}
