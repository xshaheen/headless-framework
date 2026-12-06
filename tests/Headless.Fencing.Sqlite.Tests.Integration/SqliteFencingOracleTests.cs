// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteFencingOracleCollection>]
public sealed class SqliteFencingOracleTests(SqliteFencingFixture fixture)
    : FencingOracleTests<SqliteFencingFixture>(fixture);
