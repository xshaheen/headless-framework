// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Tests;

[Collection<SqliteMembershipFixture>]
public sealed class SqliteMembershipOracleTests(SqliteMembershipFixture fixture)
    : MembershipOracleTests<SqliteMembershipFixture>(fixture);
