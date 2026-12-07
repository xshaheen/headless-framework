// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteFencingOrdinaryKeyOracleCollection>]
public sealed class SqliteFencingOrdinaryKeyOracleTests(SqliteFencingFixture fixture)
    : FencingOrdinaryKeyOracleTests<SqliteFencingFixture>(fixture)
{
    // The SQLite clock steps in whole milliseconds; 2 ms guarantees two leases never read the same clock value.
    protected override TimeSpan ClockSpacing => TimeSpan.FromMilliseconds(2);
}
