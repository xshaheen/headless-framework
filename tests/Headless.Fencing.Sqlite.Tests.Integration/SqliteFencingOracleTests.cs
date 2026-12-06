// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteFencingFixture>]
public sealed class SqliteFencingOracleTests(SqliteFencingFixture fixture)
    : FencingOracleTests<SqliteFencingFixture>(fixture);
