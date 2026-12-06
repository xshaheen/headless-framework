// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<PostgreSqlFencingFixture>]
public sealed class PostgreSqlFencingOracleTests(PostgreSqlFencingFixture fixture)
    : FencingOracleTests<PostgreSqlFencingFixture>(fixture);
