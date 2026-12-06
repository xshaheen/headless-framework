// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerFencingFixture>]
public sealed class SqlServerFencingOracleTests(SqlServerFencingFixture fixture)
    : FencingOracleTests<SqlServerFencingFixture>(fixture);
