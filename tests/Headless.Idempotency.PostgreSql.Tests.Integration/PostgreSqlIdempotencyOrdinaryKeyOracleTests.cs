// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlIdempotencyFixture>]
public sealed class PostgreSqlIdempotencyOrdinaryKeyOracleTests(PostgreSqlIdempotencyFixture fixture)
    : IdempotencyOrdinaryKeyOracleTests<PostgreSqlIdempotencyFixture>(fixture)
{
    // clock_timestamp() has microsecond resolution, far finer than one round trip, so a 1 ms gap is ample.
    protected override TimeSpan ClockSpacing => TimeSpan.FromMilliseconds(1);
}
