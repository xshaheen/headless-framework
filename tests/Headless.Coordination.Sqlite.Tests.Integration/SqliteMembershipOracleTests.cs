// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteMembershipOracleCollection>]
public sealed class SqliteMembershipOracleTests(SqliteMembershipFixture fixture)
    : MembershipOracleTests<SqliteMembershipFixture>(fixture);
