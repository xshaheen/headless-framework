// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerIdempotencyOracleCollection>]
public sealed class SqlServerIdempotencyOracleTests(SqlServerIdempotencyFixture fixture)
    : IdempotencyOracleTests<SqlServerIdempotencyFixture>(fixture);
