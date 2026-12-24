// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerIdempotencyOrdinaryKeyOracleCollection>]
public sealed class SqlServerIdempotencyOrdinaryKeyOracleTests(SqlServerIdempotencyFixture fixture)
    : IdempotencyOrdinaryKeyOracleTests<SqlServerIdempotencyFixture>(fixture);
