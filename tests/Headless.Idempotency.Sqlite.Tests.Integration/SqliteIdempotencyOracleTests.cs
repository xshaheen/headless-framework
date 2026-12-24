// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteIdempotencyOracleCollection>]
public sealed class SqliteIdempotencyOracleTests(SqliteIdempotencyFixture fixture)
    : IdempotencyOracleTests<SqliteIdempotencyFixture>(fixture)
{
    // The SQLite clock steps in whole milliseconds; 2 ms guarantees two writes never share a clock value.
    protected override TimeSpan ClockSpacing => TimeSpan.FromMilliseconds(2);
}
