// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqlServerFencingOrdinaryKeyOracleCollection>]
public sealed class SqlServerFencingOrdinaryKeyOracleTests(SqlServerFencingFixture fixture)
    : FencingOrdinaryKeyOracleTests<SqlServerFencingFixture>(fixture);
