// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>The fenced-row conformance suite on SQL Server with read committed snapshot isolation off.</summary>
[Collection<SqlServerFencingFixture>]
public sealed class SqlServerFencedRowsConformanceTests(SqlServerFencingFixture fixture)
    : FencedRowsConformanceTests<SqlServerFencingFixture>(fixture)
{
    [Fact]
    public override Task should_skip_a_row_another_transaction_claimed_without_waiting_for_it()
    {
        return base.should_skip_a_row_another_transaction_claimed_without_waiting_for_it();
    }
}
