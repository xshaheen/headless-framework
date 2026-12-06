// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

/// <summary>The fenced-row conformance suite on PostgreSQL.</summary>
[Collection<PostgreSqlFencingFixture>]
public sealed class PostgreSqlFencedRowsConformanceTests(PostgreSqlFencingFixture fixture)
    : FencedRowsConformanceTests<PostgreSqlFencingFixture>(fixture)
{
    [Fact]
    public override Task should_skip_a_row_another_transaction_claimed_without_waiting_for_it()
    {
        return base.should_skip_a_row_another_transaction_claimed_without_waiting_for_it();
    }
}
