// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteFencingOracleCollection>]
public sealed class SqliteFencingOracleTests(SqliteFencingFixture fixture)
    : FencingOracleTests<SqliteFencingFixture>(fixture)
{
    // The SQLite clock steps in whole milliseconds; 2 ms guarantees two leases never read the same clock value.
    protected override TimeSpan ClockSpacing => TimeSpan.FromMilliseconds(2);
}
