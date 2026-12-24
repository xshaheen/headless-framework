// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerIdempotencyFixture>]
public sealed class SqlServerIdempotencyConformanceTests(SqlServerIdempotencyFixture fixture)
    : DurableIdempotencyConformanceTests<SqlServerIdempotencyFixture>(fixture);
