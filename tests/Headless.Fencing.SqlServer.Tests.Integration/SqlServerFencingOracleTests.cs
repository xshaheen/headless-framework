// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerFencingOracleCollection>]
public sealed class SqlServerFencingOracleTests(SqlServerFencingFixture fixture)
    : FencingOracleTests<SqlServerFencingFixture>(fixture);
